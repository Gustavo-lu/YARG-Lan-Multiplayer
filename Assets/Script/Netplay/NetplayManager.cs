using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Cysharp.Threading.Tasks;
using UnityEngine;
using YARG.Core.Input;
using YARG.Core.IO;
using YARG.Core.Logging;
using YARG.Core.Replays;
using YARG.Core.Song;
using YARG.Gameplay;
using YARG.Gameplay.HUD;
using YARG.Gameplay.Player;
using YARG.Menu;
using YARG.Menu.MusicLibrary;
using YARG.Menu.Persistent;
using YARG.Player;
using YARG.Settings;
using YARG.Song;

namespace YARG.Netplay
{
    public enum NetplayMode
    {
        Off,
        Host,
        Client
    }

    /// <summary>
    /// LAN multiplayer. The host picks the song; every PC then simulates the whole band:
    /// remote players are replay-style players whose inputs arrive over TCP, so the engines
    /// (and therefore band happiness / failing) stay deterministic on every machine.
    /// Star topology: clients talk only to the host, the host relays.
    /// </summary>
    public class NetplayManager : MonoBehaviour
    {
        // Remote engines run this far behind so their inputs arrive before they are needed (LAN latency is a few ms)
        public const double REMOTE_INPUT_DELAY = 0.08;

        private const float HOST_WAIT_TIMEOUT = 120f;
        private const int   MAX_MESSAGE_SIZE  = 16 * 1024 * 1024;

        private enum Msg : byte
        {
            // Local only, never sent over the wire
            Connected,
            Disconnected,

            Welcome,
            Song,
            Frames,
            Start,
            Input,
            Pause,
            Library,  // client -> host: player name + every song hash the client has
            Common,   // host -> clients: songs everyone has
            Turn,     // host -> clients: whose turn it is to pick the song
            PickSong, // client -> host: the client whose turn it is picked a song
            Restart,  // someone restarted the song: everyone restarts
            Quit,     // someone quit the song: everyone quits
        }

        private class Peer
        {
            public int           Id;
            public TcpClient     Tcp;
            public NetworkStream Stream;
            public readonly object WriteLock = new();
        }

        public static NetplayManager Instance { get; private set; }

        /// <summary>True from the moment a song is chosen together until gameplay is left.</summary>
        public static bool InSession { get; private set; }

        /// <summary>Songs every connected PC has, or null when nobody is connected (no filtering).</summary>
        public static HashSet<HashWrapper> CommonSongs { get; private set; }

        public static bool IsSongAllowed(SongEntry song) => CommonSongs == null || CommonSongs.Contains(song.Hash);

        private readonly ConcurrentQueue<(Peer From, Msg Type, byte[] Data)> _inbox = new();
        private readonly List<Peer> _peers = new(); // host: its clients, client: only the host

        private NetplayMode             _mode;
        private TcpListener             _listener;
        private CancellationTokenSource _cancel;
        private int                     _myId;
        private int                     _nextPeerId;

        // Session state
        private readonly Dictionary<int, HashSet<HashWrapper>> _libraries = new(); // host only

        // Song picking rotates between PCs: host first, then clients in the order they joined
        private readonly List<int>              _turnOrder = new(); // host only
        private readonly Dictionary<int, string> _names    = new(); // host only
        private int    _turnIndex;
        private int    _turnPeer = -1;
        private string _turnName;
        private readonly Dictionary<int, byte[][]>               _framesByPeer = new();
        private readonly Dictionary<(int, int), BasePlayer> _remotePlayers = new();
        private bool        _startReceived;
        private SongEntry   _pendingSong;
        private float       _hostSpeed = 1f;
        private GameManager _gameManager;
        private bool        _applyingRemotePause;
        private bool        _settingsDirty = true;
        private bool        _restarting; // the gameplay scene is reloading: keep the session

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void Create()
        {
            var obj = new GameObject(nameof(NetplayManager));
            DontDestroyOnLoad(obj);
            Instance = obj.AddComponent<NetplayManager>();
        }

        private void OnDestroy()
        {
            Shutdown();
        }

        public static NetplayMode Mode => Instance != null ? Instance._mode : NetplayMode.Off;
        public static int ConnectedPeers => Instance != null ? Instance._peers.Count : 0;

        /// <summary>Starts hosting, joins (uses the NetplayHostIP setting) or goes offline. Not saved: the game always starts offline.</summary>
        public static void SetMode(NetplayMode mode)
        {
            if (Instance == null) return;

            Instance._mode = mode;
            Instance._settingsDirty = true;
        }

        /// <summary>This PC's LAN IPv4 addresses, for the other players to type in.</summary>
        public static string LocalAddresses()
        {
            var addresses = new List<string>();
            try
            {
                foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up ||
                        nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback)
                    {
                        continue;
                    }

                    foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                    {
                        if (unicast.Address.AddressFamily == AddressFamily.InterNetwork)
                        {
                            addresses.Add(unicast.Address.ToString());
                        }
                    }
                }
            }
            catch (Exception e)
            {
                YargLogger.LogException(e, "Netplay: failed to list network interfaces");
            }

            return addresses.Count > 0 ? string.Join(", ", addresses) : "unknown";
        }

        /// <summary>Called when any netplay setting changes (also once for each of them on settings load).</summary>
        public static void ApplySettingsIfRunning()
        {
            // Applied on the next frame so several changes restart the connection only once
            if (Instance != null) Instance._settingsDirty = true;
        }

        private void ApplySettings()
        {
            Shutdown();

            var settings = SettingsManager.Settings;
            int port = settings.NetplayPort.Value;

            _cancel = new CancellationTokenSource();
            var token = _cancel.Token;

            _turnOrder.Clear();
            _names.Clear();
            _turnIndex = 0;
            _turnPeer = -1;

            if (_mode == NetplayMode.Host)
            {
                _myId = 0;
                _nextPeerId = 0;
                _turnOrder.Add(_myId);
                try
                {
                    _listener = new TcpListener(IPAddress.Any, port);
                    _listener.Start();
                }
                catch (Exception e)
                {
                    YargLogger.LogException(e, "Netplay: failed to start host");
                    ToastManager.ToastError($"LAN: could not open port {port}");
                    _listener = null;
                    return;
                }

                ToastManager.ToastInformation($"LAN: room open, friends join with IP {LocalAddresses()}");
                Task.Run(() => AcceptLoop(_listener, token));
            }
            else if (_mode == NetplayMode.Client)
            {
                _myId = -1; // assigned by the host's Welcome
                Task.Run(() => ConnectLoop(settings.NetplayHostIP.Value, port, token));
            }
        }

        private void Shutdown()
        {
            _cancel?.Cancel();
            _cancel = null;

            _listener?.Stop();
            _listener = null;

            foreach (var peer in _peers)
            {
                peer.Tcp.Close();
            }
            _peers.Clear();
            while (_inbox.TryDequeue(out _)) { }

            _libraries.Clear();
            SetCommonSongs(null);
            EndSession();
        }

        #region Threads

        private async Task AcceptLoop(TcpListener listener, CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                TcpClient tcp;
                try
                {
                    tcp = await listener.AcceptTcpClientAsync();
                }
                catch
                {
                    // Listener stopped
                    return;
                }

                var peer = new Peer { Id = Interlocked.Increment(ref _nextPeerId), Tcp = tcp };
                StartReading(peer, token);
            }
        }

        private async Task ConnectLoop(string ip, int port, CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                var tcp = new TcpClient();
                try
                {
                    await tcp.ConnectAsync(ip, port);
                }
                catch
                {
                    tcp.Close();
                    try { await Task.Delay(3000, token); } catch { return; }
                    continue;
                }

                var peer = new Peer { Id = 0, Tcp = tcp };
                var disconnected = StartReading(peer, token);

                // Reconnect if the host goes away
                await disconnected;
            }
        }

        private Task StartReading(Peer peer, CancellationToken token)
        {
            peer.Tcp.NoDelay = true;
            peer.Stream = peer.Tcp.GetStream();

            if (token.IsCancellationRequested)
            {
                peer.Tcp.Close();
                return Task.CompletedTask;
            }

            _inbox.Enqueue((peer, Msg.Connected, null));

            return Task.Run(() =>
            {
                try
                {
                    var reader = new BinaryReader(peer.Stream);
                    while (!token.IsCancellationRequested)
                    {
                        int length = reader.ReadInt32();
                        if (length < 1 || length > MAX_MESSAGE_SIZE)
                        {
                            throw new InvalidDataException($"Bad message length {length}");
                        }

                        var type = (Msg) reader.ReadByte();
                        var data = reader.ReadBytes(length - 1);
                        if (data.Length != length - 1)
                        {
                            throw new EndOfStreamException();
                        }

                        _inbox.Enqueue((peer, type, data));
                    }
                }
                catch (Exception e) when (!token.IsCancellationRequested)
                {
                    YargLogger.LogInfo($"Netplay: peer {peer.Id} disconnected ({e.Message})");
                }
                catch
                {
                    // Shutting down
                }

                peer.Tcp.Close();
                if (!token.IsCancellationRequested)
                {
                    _inbox.Enqueue((peer, Msg.Disconnected, null));
                }
            });
        }

        #endregion

        #region Sending

        private static byte[] Build(Msg type, Action<BinaryWriter> write)
        {
            using var ms = new MemoryStream();
            using var writer = new BinaryWriter(ms);
            writer.Write(0); // length placeholder
            writer.Write((byte) type);
            write?.Invoke(writer);
            writer.Flush();

            var bytes = ms.ToArray();
            BitConverter.TryWriteBytes(bytes.AsSpan(0, 4), bytes.Length - 4);
            return bytes;
        }

        private void SendRaw(Peer peer, byte[] bytes)
        {
            try
            {
                lock (peer.WriteLock)
                {
                    peer.Stream.Write(bytes, 0, bytes.Length);
                }
            }
            catch (Exception e)
            {
                // The reader thread will notice and report the disconnect
                YargLogger.LogWarning($"Netplay: send to peer {peer.Id} failed: {e.Message}");
                peer.Tcp.Close();
            }
        }

        private void Send(Peer peer, Msg type, Action<BinaryWriter> write) => SendRaw(peer, Build(type, write));

        private void Broadcast(byte[] bytes, Peer except = null)
        {
            foreach (var peer in _peers)
            {
                if (peer != except) SendRaw(peer, bytes);
            }
        }

        private void Broadcast(Msg type, Action<BinaryWriter> write) => Broadcast(Build(type, write));

        #endregion

        #region Receiving

        private void Update()
        {
            if (_settingsDirty && SettingsManager.Settings != null)
            {
                _settingsDirty = false;
                ApplySettings();
            }

            while (_inbox.TryDequeue(out var message))
            {
                try
                {
                    Handle(message.From, message.Type, message.Data);
                }
                catch (Exception e)
                {
                    YargLogger.LogException(e, $"Netplay: failed to handle {message.Type}");
                }
            }
        }

        private void Handle(Peer from, Msg type, byte[] data)
        {
            var reader = data != null ? new BinaryReader(new MemoryStream(data)) : null;

            switch (type)
            {
                case Msg.Connected:
                    _peers.Add(from);
                    if (_mode == NetplayMode.Host)
                    {
                        Send(from, Msg.Welcome, w => w.Write(from.Id));
                        ToastManager.ToastSuccess($"LAN: player {from.Id} connected ({_peers.Count} total)");
                        _turnOrder.Add(from.Id);
                        UpdateTurn();
                    }
                    else
                    {
                        ToastManager.ToastSuccess("LAN: connected to host");
                    }
                    break;

                case Msg.Disconnected:
                    if (_peers.Remove(from))
                    {
                        ToastManager.ToastWarning(_mode == NetplayMode.Host
                            ? $"LAN: player {from.Id} disconnected"
                            : "LAN: lost connection to host");
                    }

                    if (_mode == NetplayMode.Host)
                    {
                        _libraries.Remove(from.Id);
                        UpdateCommonSongs();

                        int turnPos = _turnOrder.IndexOf(from.Id);
                        _turnOrder.Remove(from.Id);
                        if (turnPos >= 0 && turnPos < _turnIndex) _turnIndex--;
                        UpdateTurn();
                    }
                    else
                    {
                        SetCommonSongs(null);
                        _turnPeer = -1;
                    }
                    break;

                case Msg.Welcome:
                {
                    _myId = reader.ReadInt32();
                    var hashes = SongContainer.SongsByHash.Keys.ToList();
                    string name = LocalName();
                    Send(from, Msg.Library, w =>
                    {
                        w.Write(name);
                        WriteHashes(w, hashes);
                    });
                    break;
                }

                case Msg.Library:
                    if (_mode == NetplayMode.Host)
                    {
                        _names[from.Id] = reader.ReadString();
                        _libraries[from.Id] = ReadHashes(reader);
                        UpdateCommonSongs();
                        UpdateTurn(); // the name is known now
                    }
                    break;

                case Msg.Common:
                    SetCommonSongs(ReadHashes(reader));
                    break;

                case Msg.Turn:
                {
                    int turnPeer = reader.ReadInt32();
                    _turnName = reader.ReadString();
                    SettingsManager.Settings.NoFail.Value = (NoFailMode) reader.ReadInt32();
                    SetTurn(turnPeer);
                    break;
                }

                case Msg.PickSong:
                    OnPickSongMessage(from, reader, data);
                    break;

                case Msg.Song:
                    OnSongMessage(reader);
                    break;

                case Msg.Frames:
                    // Accepted while the host is still choosing its instrument for a client's pick
                    if (_mode == NetplayMode.Host && (InSession || _pendingSong != null))
                    {
                        _framesByPeer[from.Id] = ReadFrames(reader);
                    }
                    break;

                case Msg.Start:
                {
                    int count = reader.ReadInt32();
                    for (int i = 0; i < count; i++)
                    {
                        int peerId = reader.ReadInt32();
                        _framesByPeer[peerId] = ReadFrames(reader);
                    }
                    _startReceived = true;
                    break;
                }

                case Msg.Input:
                {
                    if (_mode == NetplayMode.Host)
                    {
                        Broadcast(Build(Msg.Input, w => w.Write(data)), except: from);
                    }

                    int peerId = reader.ReadInt32();
                    int index = reader.ReadInt32();
                    var input = new GameInput(reader.ReadDouble(), reader.ReadInt32(), reader.ReadInt32());
                    if (_remotePlayers.TryGetValue((peerId, index), out var player))
                    {
                        player.AddRemoteInput(input);
                    }
                    break;
                }

                case Msg.Restart:
                case Msg.Quit:
                    if (_mode == NetplayMode.Host)
                    {
                        Broadcast(Build(type, null), except: from);
                    }

                    if (InSession && GlobalVariables.Instance.CurrentScene == SceneIndex.Gameplay)
                    {
                        if (type == Msg.Restart)
                        {
                            PrepareRestart();
                            GlobalVariables.Instance.LoadScene(SceneIndex.Gameplay);
                        }
                        else if (_gameManager != null)
                        {
                            _gameManager.ForceQuitSong();
                        }
                        else
                        {
                            // Still loading (waiting for the band)
                            GlobalVariables.State = PersistentState.Default;
                            GlobalVariables.Instance.LoadScene(SceneIndex.Menu);
                        }
                    }
                    break;

                case Msg.Pause:
                {
                    if (_mode == NetplayMode.Host)
                    {
                        Broadcast(Build(Msg.Pause, w => w.Write(data)), except: from);
                    }

                    bool paused = reader.ReadBoolean();
                    var gm = _gameManager;
                    if (gm == null || !gm.IsSongStarted || gm.PlayerHasFailed || gm.Paused == paused)
                    {
                        break;
                    }

                    _applyingRemotePause = true;
                    try
                    {
                        gm.SetPaused(paused);
                    }
                    finally
                    {
                        _applyingRemotePause = false;
                    }
                    break;
                }
            }
        }

        private void OnSongMessage(BinaryReader reader)
        {
            var hash = HashWrapper.Deserialize(reader.BaseStream);
            float speed = reader.ReadSingle();
            var noFail = (NoFailMode) reader.ReadInt32();

            _framesByPeer.Clear();
            _startReceived = false;

            if (!SongContainer.SongsByHash.TryGetValue(hash, out var songs))
            {
                ToastManager.ToastError("LAN: the host picked a song you don't have");
                return;
            }

            if (GlobalVariables.Instance.CurrentScene != SceneIndex.Menu || MenuManager.Instance == null)
            {
                ToastManager.ToastWarning("LAN: the host started a song, go back to the menu to join");
                return;
            }

            // The fail rules must match on every PC or the band would fail on one machine only
            SettingsManager.Settings.NoFail.Value = noFail;
            JoinSong(songs[0], speed);
        }

        // Host: the client whose turn it is picked a song (it already chose its instrument)
        private void OnPickSongMessage(Peer from, BinaryReader reader, byte[] data)
        {
            if (_mode != NetplayMode.Host) return;

            var hash = HashWrapper.Deserialize(reader.BaseStream);
            float speed = reader.ReadSingle();

            bool canJoin = from.Id == _turnPeer && !InSession && _pendingSong == null &&
                GlobalVariables.Instance.CurrentScene == SceneIndex.Menu && MenuManager.Instance != null &&
                SongContainer.SongsByHash.ContainsKey(hash);
            if (!canJoin)
            {
                // shortcut: the picker then plays alone (empty band); a proper "rejected" reply could send it back to the menu
                ToastManager.ToastWarning($"LAN: {_turnName} picked a song, go back to the music library to join");
                Send(from, Msg.Start, w => w.Write(0));
                return;
            }

            _framesByPeer.Clear();
            _remotePlayers.Clear();

            // Everyone else gets the usual song announcement with the host's fail rules
            var noFail = SettingsManager.Settings.NoFail.Value;
            Broadcast(Build(Msg.Song, w =>
            {
                hash.Serialize(w);
                w.Write(speed);
                w.Write((int) noFail);
            }), except: from);

            JoinSong(SongContainer.SongsByHash[hash][0], speed);
        }

        // Opens the difficulty select for a song somebody else picked
        private void JoinSong(SongEntry song, float speed)
        {
            _pendingSong = song;
            _hostSpeed = speed;

            GlobalVariables.State = PersistentState.Default;
            GlobalVariables.State.CurrentSong = song;
            // An open dialog (e.g. the LAN menu) would make the difficulty select throw
            if (DialogManager.Instance.IsDialogShowing) DialogManager.Instance.ClearDialog();
            MenuManager.Instance.PushMenu(MenuManager.Menu.DifficultySelect);
            ToastManager.ToastInformation($"LAN: {_turnName} picked {song.Name}, choose your instrument");
        }

        // Host: recompute whose turn it is and tell everyone
        private void UpdateTurn()
        {
            if (_turnOrder.Count == 0) return;
            if (_turnIndex >= _turnOrder.Count) _turnIndex = 0;

            int turnPeer = _turnOrder[_turnIndex];
            _turnName = _names.TryGetValue(turnPeer, out var name) ? name : $"Player {turnPeer}";
            string turnName = _turnName;
            var noFail = SettingsManager.Settings.NoFail.Value;
            Broadcast(Msg.Turn, w =>
            {
                w.Write(turnPeer);
                w.Write(turnName);
                w.Write((int) noFail);
            });

            SetTurn(turnPeer);
        }

        private void SetTurn(int turnPeer)
        {
            if (turnPeer == _turnPeer) return;

            _turnPeer = turnPeer;
            if (_peers.Count == 0) return;

            if (turnPeer == _myId)
                ToastManager.ToastSuccess("LAN: your turn to pick a song!");
            else
                ToastManager.ToastInformation($"LAN: {_turnName} is picking the song");
        }

        private static string LocalName()
        {
            return PlayerContainer.Players.FirstOrDefault(p => !p.SittingOut)?.Profile.Name ?? "Player";
        }

        #endregion

        // Host: intersect every library and tell the clients
        private void UpdateCommonSongs()
        {
            if (_libraries.Count == 0)
            {
                SetCommonSongs(null);
                return;
            }

            var common = new HashSet<HashWrapper>(SongContainer.SongsByHash.Keys);
            foreach (var library in _libraries.Values)
            {
                common.IntersectWith(library);
            }

            SetCommonSongs(common);
            var list = common.ToList();
            Broadcast(Msg.Common, w => WriteHashes(w, list));
        }

        private static void SetCommonSongs(HashSet<HashWrapper> common)
        {
            if (common == null && CommonSongs == null) return;

            CommonSongs = common;
            if (common != null)
            {
                ToastManager.ToastInformation($"LAN: {common.Count} songs in common");
            }

            // Re-filter the library if it's open
            var library = FindFirstObjectByType<MusicLibraryMenu>();
            if (library != null)
            {
                library.RefreshAndReselect();
            }
        }

        #region Session API (called by the game)

        /// <summary>
        /// Called by the difficulty select right before loading gameplay.
        /// </summary>
        public static void OnSongChosen()
        {
            var nm = Instance;
            if (nm == null || nm._peers.Count == 0) return;

            ref var state = ref GlobalVariables.State;
            if (state.IsPractice || state.IsReplay || state.PlayingAShow) return;

            var song = state.CurrentSong;
            if (nm._pendingSong != null && song == nm._pendingSong)
            {
                // Joining a song somebody else picked
                state.SongSpeed = nm._hostSpeed;
                nm._pendingSong = null;
                InSession = true;
                return;
            }

            if (!nm.IsMyTurn) return; // Not our pick (blocked in the library), plays alone

            nm._framesByPeer.Clear();
            nm._remotePlayers.Clear();
            nm._startReceived = false;
            InSession = true;

            float speed = state.SongSpeed;
            if (nm._mode == NetplayMode.Host)
            {
                var noFail = SettingsManager.Settings.NoFail.Value;
                nm.Broadcast(Msg.Song, w =>
                {
                    song.Hash.Serialize(w);
                    w.Write(speed);
                    w.Write((int) noFail);
                });
            }
            else
            {
                nm.Send(nm._peers[0], Msg.PickSong, w =>
                {
                    song.Hash.Serialize(w);
                    w.Write(speed);
                });
            }
        }

        private bool IsMyTurn => _peers.Count == 0 || _turnPeer == -1 || _turnPeer == _myId;

        /// <summary>
        /// Called by the music library before opening a song; false (with a toast) when it is another PC's turn.
        /// </summary>
        public static bool CanPickSong()
        {
            var nm = Instance;
            if (nm == null || nm.IsMyTurn) return true;

            ToastManager.ToastWarning($"LAN: it's {nm._turnName}'s turn to pick the song");
            return false;
        }

        /// <summary>
        /// Sends the local players to everyone and waits until the whole band is known.
        /// Returns the remote players to spawn.
        /// </summary>
        public static async UniTask<List<YargPlayer>> ExchangePlayers(GameManager gameManager,
            IReadOnlyList<BasePlayer> localPlayers)
        {
            var nm = Instance;
            nm._gameManager = gameManager;

            var mine = new byte[localPlayers.Count][];
            for (int i = 0; i < localPlayers.Count; i++)
            {
                localPlayers[i].Player.NetIndex = i;
                mine[i] = SerializeFrame(localPlayers[i].ConstructReplayData().Frame);
            }

            if (nm._mode == NetplayMode.Host)
            {
                float deadline = Time.realtimeSinceStartup + HOST_WAIT_TIMEOUT;
                await UniTask.WaitUntil(() =>
                    nm._peers.All(p => nm._framesByPeer.ContainsKey(p.Id)) ||
                    Time.realtimeSinceStartup > deadline);

                nm._framesByPeer[nm._myId] = mine;
                var all = nm._framesByPeer.ToList();
                nm.Broadcast(Msg.Start, w =>
                {
                    w.Write(all.Count);
                    foreach (var (peerId, frames) in all)
                    {
                        w.Write(peerId);
                        WriteFrames(w, frames);
                    }
                });
            }
            else if (nm._peers.Count > 0)
            {
                nm.Send(nm._peers[0], Msg.Frames, w => WriteFrames(w, mine));
                await UniTask.WaitUntil(() => nm._startReceived || nm._peers.Count == 0);
            }

            var remote = new List<YargPlayer>();
            foreach (var (peerId, frames) in nm._framesByPeer)
            {
                if (peerId == nm._myId) continue;

                for (int i = 0; i < frames.Length; i++)
                {
                    var player = new YargPlayer(DeserializeFrame(frames[i]), null)
                    {
                        IsRemote = true,
                        NetPeer = peerId,
                        NetIndex = i,
                    };
                    remote.Add(player);
                }
            }

            return remote;
        }

        public static void RegisterRemotePlayers(IEnumerable<BasePlayer> players)
        {
            foreach (var player in players)
            {
                Instance._remotePlayers[(player.Player.NetPeer, player.Player.NetIndex)] = player;
            }
        }

        /// <summary>Restarts the song on every PC. Call before reloading the gameplay scene.</summary>
        public static void SendRestart()
        {
            var nm = Instance;
            if (!InSession || nm == null) return;

            nm.Broadcast(Msg.Restart, null);
            nm.PrepareRestart();
        }

        /// <summary>Quits the song on every PC.</summary>
        public static void SendQuit()
        {
            var nm = Instance;
            if (!InSession || nm == null) return;

            nm.Broadcast(Msg.Quit, null);
        }

        // Frames are cleared now, not when the old scene is destroyed, so a fast peer's new frames are not lost
        private void PrepareRestart()
        {
            _restarting = true;
            _remotePlayers.Clear();
            _framesByPeer.Clear();
            _startReceived = false;
            _gameManager = null;
        }

        public static void EndSession()
        {
            if (Instance != null && Instance._restarting)
            {
                Instance._restarting = false;
                return;
            }

            bool wasInSession = InSession;
            InSession = false;
            if (Instance == null) return;

            // A song was played together: next PC picks
            if (wasInSession && Instance._mode == NetplayMode.Host && Instance._turnOrder.Count > 0)
            {
                Instance._turnIndex = (Instance._turnIndex + 1) % Instance._turnOrder.Count;
                Instance.UpdateTurn();
            }

            Instance._remotePlayers.Clear();
            Instance._framesByPeer.Clear();
            Instance._startReceived = false;
            Instance._gameManager = null;
        }

        public static void SendInput(BasePlayer player, GameInput input)
        {
            var nm = Instance;
            if (!InSession || nm == null || player.Player.IsRemote || player.Player.NetIndex < 0) return;

            int peerId = nm._myId;
            int index = player.Player.NetIndex;
            nm.Broadcast(Msg.Input, w =>
            {
                w.Write(peerId);
                w.Write(index);
                w.Write(input.Time);
                w.Write(input.Action);
                w.Write(input.Integer);
            });
        }

        public static void SendPause(bool paused)
        {
            var nm = Instance;
            if (!InSession || nm == null || nm._applyingRemotePause) return;

            nm.Broadcast(Msg.Pause, w => w.Write(paused));
        }

        #endregion

        #region Serialization

        private static void WriteHashes(BinaryWriter writer, List<HashWrapper> hashes)
        {
            writer.Write(hashes.Count);
            foreach (var hash in hashes)
            {
                hash.Serialize(writer);
            }
        }

        private static HashSet<HashWrapper> ReadHashes(BinaryReader reader)
        {
            int count = reader.ReadInt32();
            var set = new HashSet<HashWrapper>(count);
            for (int i = 0; i < count; i++)
            {
                set.Add(HashWrapper.Deserialize(reader.BaseStream));
            }
            return set;
        }

        private static void WriteFrames(BinaryWriter writer, byte[][] frames)
        {
            writer.Write(frames.Length);
            foreach (var frame in frames)
            {
                writer.Write(frame.Length);
                writer.Write(frame);
            }
        }

        private static byte[][] ReadFrames(BinaryReader reader)
        {
            var frames = new byte[reader.ReadInt32()][];
            for (int i = 0; i < frames.Length; i++)
            {
                frames[i] = reader.ReadBytes(reader.ReadInt32());
            }
            return frames;
        }

        private static byte[] SerializeFrame(ReplayFrame frame)
        {
            using var ms = new MemoryStream();
            using var writer = new BinaryWriter(ms);
            frame.Serialize(writer);
            writer.Flush();
            return ms.ToArray();
        }

        private static ReplayFrame DeserializeFrame(byte[] bytes)
        {
            using var array = FixedArray.Read(new MemoryStream(bytes), bytes.Length);
            var stream = array.ToValueStream();
            return new ReplayFrame(ref stream, ReplayIO.REPLAY_VERSIONS.CURRENT);
        }

        #endregion
    }
}
