using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.Events;
using UnityEngine.UI;
using YARG.Core.Input;
using YARG.Core.IO;
using YARG.Core.Logging;
using YARG.Core.Replays;
using YARG.Core.Song;
using YARG.Gameplay;
using YARG.Gameplay.HUD;
using YARG.Gameplay.Player;
using YARG.Menu;
using YARG.Menu.Data;
using YARG.Menu.Dialogs;
using YARG.Menu.Main;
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
    /// LAN multiplayer. Everyone builds a shared setlist, the host plays it song by song; every PC simulates the whole band:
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
        private const string BEACON           = "YARGLAN1"; // host -> UDP broadcast, so clients find the room without typing an IP
        private const float  HOST_SEEN_TIMEOUT = 5f;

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
            Library,  // client -> host: every song hash the client has
            Common,   // host -> clients: songs everyone has
            Restart,  // someone restarted the song: everyone restarts
            Quit,     // someone left the song (difficulty select, loading or gameplay): everyone leaves it
            Setlist,       // host -> clients: playing flag + the songs still to play, in order
            SetlistAdd,    // client -> host
            SetlistRemove, // client -> host
            SetlistStart,  // client -> host
            Presence,      // client -> host: whether this PC is choosing songs (music library / difficulty select)
            LibraryCount,  // host -> clients: how many PCs are choosing songs
            SetlistAdded,  // host -> clients: who added which song (a notification, the modal only opens for the adder)
            Next,          // someone skipped to the next song: everyone leaves it, the playlist goes on
            Clock,         // every frame in gameplay: this PC's input time, so remote engines never judge notes whose inputs have not arrived
            Ping,          // client -> host: the client's clock, answered on the reader thread
            Pong,          // host -> client: the ping's clock + the host's clock, so the client knows the host's time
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
        private readonly ConcurrentQueue<(string Ip, string Name)> _beacons = new();
        private readonly Dictionary<string, (string Name, float Seen)> _hosts = new();

        /// <summary>Raised when a room shows up on the network.</summary>
        public static event Action HostsChanged;
        private readonly List<Peer> _peers = new(); // host: its clients, client: only the host

        private NetplayMode             _mode;
        private TcpListener             _listener;
        private CancellationTokenSource _cancel;
        private int                     _myId;
        private int                     _nextPeerId;

        // Session state
        private readonly Dictionary<int, HashSet<HashWrapper>> _libraries = new(); // host only

        // The songs still to play (the host owns it, clients get copies)
        private List<HashWrapper> _setlist = new();
        private bool              _setlistPlaying;
        private ListDialog        _setlistDialog;
        private bool              _showSetlist;
        private bool              _openSetlistOnUpdate; // this PC added a song: open the modal when the new setlist arrives
        private SongEntry         _queuedSong;    // announced, joined once this PC is back in the music library
        private float             _joinNotBefore;
        private SceneIndex        _lastScene;
        private bool              _goToMainMenu;  // the host closed the room

        private readonly Dictionary<int, bool> _inLibrary = new(); // host only
        private bool _myInLibrary;
        private bool _presenceDirty;

        /// <summary>How many PCs in the room are in the music library or difficulty select.</summary>
        public static int PlayersInLibrary { get; private set; }

        public static bool InRoom => Mode != NetplayMode.Off;
        private readonly Dictionary<int, byte[][]>               _framesByPeer = new();
        private readonly Dictionary<(int, int), BasePlayer> _remotePlayers = new();
        private readonly Dictionary<int, double>            _peerClocks = new();
        private bool        _startReceived;
        private double      _startAt;        // when the song starts, on the host's clock
        private double      _hostOffset;     // host clock - this PC's clock (0 on the host)
        private double      _bestPingRtt = double.MaxValue;
        private readonly object _clockLock = new();
        private const double START_LEAD = 3;   // seconds between the host sending Start and everyone starting the song
        private const int    PING_COUNT = 5;
        private SongEntry   _pendingSong;   // in the difficulty select for this song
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
            var addresses = LocalIPv4().Select(u => u.Address.ToString()).ToList();
            return addresses.Count > 0 ? string.Join(", ", addresses) : "unknown";
        }

        private static List<UnicastIPAddressInformation> LocalIPv4()
        {
            var addresses = new List<UnicastIPAddressInformation>();
            try
            {
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up ||
                        nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    {
                        continue;
                    }

                    foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                    {
                        if (unicast.Address.AddressFamily == AddressFamily.InterNetwork)
                        {
                            addresses.Add(unicast);
                        }
                    }
                }
            }
            catch (Exception e)
            {
                YargLogger.LogException(e, "Netplay: failed to list network interfaces");
            }

            return addresses;
        }

        /// <summary>Rooms heard on the network in the last few seconds.</summary>
        public static List<(string Ip, string Name)> FoundHosts => Instance == null ? new() : Instance._hosts
            .Where(h => Time.realtimeSinceStartup - h.Value.Seen < HOST_SEEN_TIMEOUT)
            .Select(h => (h.Key, h.Value.Name)).ToList();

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

            if (_mode == NetplayMode.Host)
            {
                _myId = 0;
                _nextPeerId = 0;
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
                string beacon = $"{BEACON}\n{LocalName()}";
                Task.Run(() => BeaconLoop(beacon, port, token));
            }
            else if (_mode == NetplayMode.Client)
            {
                _myId = -1; // assigned by the host's Welcome
                Task.Run(() => ConnectLoop(settings.NetplayHostIP.Value, port, token));
            }
            else
            {
                Task.Run(() => ListenBeacons(port, token));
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
            _inLibrary.Clear();
            PlayersInLibrary = 0;
            _presenceDirty = true;
            SetCommonSongs(null);
            ClearSetlist();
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

                        // Clock sync is handled here, not in Update, so a frame of latency does not skew it
                        if (type == Msg.Ping)
                        {
                            double hostNow = Now;
                            Send(peer, Msg.Pong, w =>
                            {
                                w.Write(data);
                                w.Write(hostNow);
                            });
                            continue;
                        }

                        if (type == Msg.Pong)
                        {
                            OnPong(data, Now);
                            continue;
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

        private static async Task BeaconLoop(string text, int port, CancellationToken token)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            using var udp = new UdpClient { EnableBroadcast = true };
            while (!token.IsCancellationRequested)
            {
                // The global broadcast alone can leave on the wrong network card, so also each subnet's own
                var targets = new HashSet<IPAddress> { IPAddress.Broadcast };
                foreach (var unicast in LocalIPv4())
                {
                    try
                    {
                        var ip = unicast.Address.GetAddressBytes();
                        var mask = unicast.IPv4Mask.GetAddressBytes();
                        for (int i = 0; i < 4; i++) ip[i] |= (byte) ~mask[i];
                        targets.Add(new IPAddress(ip));
                    }
                    catch
                    {
                        // No mask for this interface
                    }
                }

                foreach (var target in targets)
                {
                    try { await udp.SendAsync(bytes, bytes.Length, new IPEndPoint(target, port)); }
                    catch { /* interface went away */ }
                }

                try { await Task.Delay(1000, token); } catch { return; }
            }
        }

        private async Task ListenBeacons(int port, CancellationToken token)
        {
            var udp = new UdpClient();
            try
            {
                udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                udp.Client.Bind(new IPEndPoint(IPAddress.Any, port));
            }
            catch (Exception e)
            {
                YargLogger.LogWarning($"Netplay: can't listen for rooms on UDP {port}: {e.Message}");
                udp.Close();
                return;
            }

            using (token.Register(() => udp.Close()))
            {
                while (!token.IsCancellationRequested)
                {
                    UdpReceiveResult result;
                    try { result = await udp.ReceiveAsync(); } catch { return; }

                    var parts = Encoding.UTF8.GetString(result.Buffer).Split('\n');
                    if (parts.Length >= 2 && parts[0] == BEACON)
                    {
                        _beacons.Enqueue((result.RemoteEndPoint.Address.ToString(), parts[1]));
                    }
                }
            }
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

            while (_beacons.TryDequeue(out var beacon))
            {
                bool isNew = !_hosts.TryGetValue(beacon.Ip, out var known) ||
                    Time.realtimeSinceStartup - known.Seen >= HOST_SEEN_TIMEOUT;
                _hosts[beacon.Ip] = (beacon.Name, Time.realtimeSinceStartup);
                if (isNew) HostsChanged?.Invoke();
            }

            var scene = GlobalVariables.Instance.CurrentScene;
            if (scene != _lastScene)
            {
                // Let the menu finish opening before pushing the difficulty select on it
                _lastScene = scene;
                _joinNotBefore = Time.realtimeSinceStartup + 1f;
            }

            if (_queuedSong != null) TryJoinQueuedSong();
            if (_goToMainMenu) TryGoToMainMenu();
            UpdatePresence();
            if (_showSetlist && Time.realtimeSinceStartup >= _joinNotBefore && ShowSetlist()) _showSetlist = false;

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
                        int count = PlayersInLibrary;
                        Send(from, Msg.LibraryCount, w => w.Write(count));
                    }
                    else
                    {
                        ToastManager.ToastSuccess("LAN: connected to host");
                        _presenceDirty = true;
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
                        _inLibrary.Remove(from.Id);
                        UpdateCommonSongs();
                        UpdateLibraryCount();
                    }
                    else
                    {
                        // The host left: the room is gone for everyone, back to the main menu
                        SetMode(NetplayMode.Off);
                        _goToMainMenu = true;
                        ToastManager.ToastWarning("LAN: the host closed the room");
                        if (InSession && GlobalVariables.Instance.CurrentScene == SceneIndex.Gameplay ||
                            GlobalVariables.Instance.CurrentScene == SceneIndex.Score)
                        {
                            GlobalVariables.State = PersistentState.Default;
                            GlobalVariables.Instance.LoadScene(SceneIndex.Menu);
                        }
                    }
                    break;

                case Msg.Welcome:
                {
                    _myId = reader.ReadInt32();
                    SyncClock();
                    var hashes = SongContainer.SongsByHash.Keys.ToList();
                    Send(from, Msg.Library, w => WriteHashes(w, hashes));
                    break;
                }

                case Msg.Library:
                    if (_mode == NetplayMode.Host)
                    {
                        _libraries[from.Id] = new HashSet<HashWrapper>(ReadHashes(reader));
                        UpdateCommonSongs();
                        BroadcastSetlist(); // the new player gets the current setlist
                    }
                    break;

                case Msg.Common:
                    SetCommonSongs(new HashSet<HashWrapper>(ReadHashes(reader)));
                    break;

                case Msg.Setlist:
                    _setlistPlaying = reader.ReadBoolean();
                    _setlist = ReadHashes(reader);
                    OnSetlistChanged();
                    break;

                case Msg.SetlistAdd:
                case Msg.SetlistRemove:
                case Msg.SetlistStart:
                    if (_mode == NetplayMode.Host)
                    {
                        var hash = type == Msg.SetlistStart ? default : HashWrapper.Deserialize(reader.BaseStream);
                        string nick = type == Msg.SetlistAdd ? reader.ReadString() : null;
                        EditSetlist(type, hash, from.Id, nick);
                    }
                    break;

                case Msg.SetlistAdded:
                {
                    int adder = reader.ReadInt32();
                    string nick = reader.ReadString();
                    ToastAdded(adder, nick, HashWrapper.Deserialize(reader.BaseStream));
                    break;
                }

                case Msg.Song:
                    OnSongMessage(from, reader);
                    break;

                case Msg.Presence:
                    if (_mode == NetplayMode.Host)
                    {
                        _inLibrary[from.Id] = reader.ReadBoolean();
                        UpdateLibraryCount();
                    }
                    break;

                case Msg.LibraryCount:
                    PlayersInLibrary = reader.ReadInt32();
                    break;

                case Msg.Frames:
                    // Accepted while the host is still on the score screen or choosing its instrument
                    if (_mode == NetplayMode.Host && (InSession || _pendingSong != null || _queuedSong != null))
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
                    _startAt = reader.ReadDouble();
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

                case Msg.Clock:
                {
                    if (_mode == NetplayMode.Host)
                    {
                        Broadcast(Build(Msg.Clock, w => w.Write(data)), except: from);
                    }

                    _peerClocks[reader.ReadInt32()] = reader.ReadDouble();
                    break;
                }

                case Msg.Next:
                    if (_mode == NetplayMode.Host)
                    {
                        Broadcast(Build(Msg.Next, null), except: from);
                    }

                    LeaveForNextSong();
                    break;

                case Msg.Restart:
                case Msg.Quit:
                    if (_mode == NetplayMode.Host)
                    {
                        Broadcast(Build(type, null), except: from);
                    }

                    bool inGameplay = InSession && GlobalVariables.Instance.CurrentScene == SceneIndex.Gameplay;
                    if (type == Msg.Restart)
                    {
                        if (inGameplay)
                        {
                            PrepareRestart();
                            GlobalVariables.Instance.LoadScene(SceneIndex.Gameplay);
                        }
                        break;
                    }

                    bool choosing = _pendingSong != null;
                    bool hadSong = choosing || _queuedSong != null || InSession;
                    OnSongCancelled();
                    if (choosing && MenuManager.Instance != null &&
                        MenuManager.Instance.CurrentMenu == MenuManager.Menu.DifficultySelect)
                    {
                        MenuManager.Instance.PopMenu();
                    }
                    else if (inGameplay)
                    {
                        // Also while still loading (waiting for the band)
                        GlobalVariables.State = PersistentState.Default;
                        GlobalVariables.Instance.LoadScene(SceneIndex.Menu);
                    }

                    if (hadSong) ToastManager.ToastWarning("LAN: someone left the song, playlist stopped");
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

        private void OnSongMessage(Peer from, BinaryReader reader)
        {
            var hash = HashWrapper.Deserialize(reader.BaseStream);
            var noFail = (NoFailMode) reader.ReadInt32();

            _framesByPeer.Clear();
            _startReceived = false;
            SyncClock(); // PC clocks drift apart slowly, so measure again for every song

            if (!SongContainer.SongsByHash.TryGetValue(hash, out var songs))
            {
                // Can't happen with the common song filter, but never leave the band waiting
                ToastManager.ToastError("LAN: the next song is one you don't have");
                Send(from, Msg.Quit, null);
                return;
            }

            // The fail rules must match on every PC or the band would fail on one machine only
            SettingsManager.Settings.NoFail.Value = noFail;
            _queuedSong = songs[0];
            ToastManager.ToastInformation($"LAN: next song: {songs[0].Name}");
        }

        // Opens the difficulty select once this PC is back in the music library (it may still be on the score screen)
        private void TryJoinQueuedSong()
        {
            var menus = MenuManager.Instance;
            if (GlobalVariables.Instance.CurrentScene != SceneIndex.Menu || menus == null ||
                Time.realtimeSinceStartup < _joinNotBefore)
            {
                return;
            }

            if (menus.CurrentMenu == MenuManager.Menu.MainMenu)
            {
                OpenLibrary();
                _joinNotBefore = Time.realtimeSinceStartup + 0.5f;
                return;
            }

            // Somewhere else (e.g. profiles): join when they come back
            if (menus.CurrentMenu != MenuManager.Menu.MusicLibrary) return;

            var song = _queuedSong;
            _queuedSong = null;
            JoinSong(song);
        }

        private void JoinSong(SongEntry song)
        {
            _pendingSong = song;

            GlobalVariables.State = PersistentState.Default;
            GlobalVariables.State.CurrentSong = song;
            // An open dialog (e.g. the setlist) would make the difficulty select throw
            if (DialogManager.Instance.IsDialogShowing) DialogManager.Instance.ClearDialog();
            MenuManager.Instance.PushMenu(MenuManager.Menu.DifficultySelect);

            string next = SongName(_setlist.FirstOrDefault());
            ToastManager.ToastInformation($"LAN: {song.Name}, choose your instrument" +
                (next != null ? $" (next: {next})" : ""));
        }

        private void TryGoToMainMenu()
        {
            var menus = MenuManager.Instance;
            if (GlobalVariables.Instance.CurrentScene != SceneIndex.Menu || menus == null ||
                Time.realtimeSinceStartup < _joinNotBefore)
            {
                return;
            }

            _goToMainMenu = false;
            if (DialogManager.Instance.IsDialogShowing) DialogManager.Instance.ClearDialog();
            while (menus.CurrentMenu is not (MenuManager.Menu.MainMenu or MenuManager.Menu.None))
            {
                menus.PopMenu();
            }
        }

        private void UpdatePresence()
        {
            bool inLibrary = _peers.Count > 0 && GlobalVariables.Instance.CurrentScene == SceneIndex.Menu &&
                MenuManager.Instance != null && MenuManager.Instance.CurrentMenu is
                    MenuManager.Menu.MusicLibrary or MenuManager.Menu.DifficultySelect;
            if (inLibrary == _myInLibrary && !_presenceDirty) return;

            _myInLibrary = inLibrary;
            _presenceDirty = false;
            if (_mode == NetplayMode.Host)
                UpdateLibraryCount();
            else if (_mode == NetplayMode.Client && _peers.Count > 0)
                Send(_peers[0], Msg.Presence, w => w.Write(inLibrary));
        }

        // Host: count the PCs choosing songs and tell everyone
        private void UpdateLibraryCount()
        {
            int count = (_myInLibrary ? 1 : 0) + _inLibrary.Values.Count(v => v);
            if (count == PlayersInLibrary) return;

            PlayersInLibrary = count;
            Broadcast(Msg.LibraryCount, w => w.Write(count));
        }

        /// <summary>Opens the music library from the main menu (no-op anywhere else).</summary>
        public static void OpenLibrary()
        {
            if (MenuManager.Instance == null || MenuManager.Instance.CurrentMenu != MenuManager.Menu.MainMenu) return;

            if (DialogManager.Instance.IsDialogShowing) DialogManager.Instance.ClearDialog();
            FindFirstObjectByType<MainMenu>()?.QuickPlay();
        }

        private static string SongName(HashWrapper hash)
        {
            return SongContainer.SongsByHash.TryGetValue(hash, out var songs) ? songs[0].Name : null;
        }

        private static string LocalName()
        {
            return Nickname ?? PlayerContainer.Players.FirstOrDefault(p => !p.SittingOut)?.Profile.Name ?? "Player";
        }

        private const string NICKNAME_PREF = "LanNickname";

        /// <summary>The name other players see (saved between sessions), or null if never set.</summary>
        public static string Nickname
        {
            get
            {
                string nick = PlayerPrefs.GetString(NICKNAME_PREF, "").Trim();
                return nick.Length > 0 ? nick : null;
            }
            set
            {
                PlayerPrefs.SetString(NICKNAME_PREF, value?.Trim() ?? "");
                PlayerPrefs.Save();
            }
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

            // A new player may lack songs already in the setlist
            if (_setlist.RemoveAll(h => !common.Contains(h)) > 0) BroadcastSetlist();
        }

        #region Setlist

        /// <summary>
        /// Called by the music library when a song is clicked. In a LAN room it adds the song
        /// to the shared setlist (true) instead of playing it alone (false).
        /// </summary>
        public static bool AddToSetlist(SongEntry song)
        {
            var nm = Instance;
            if (nm == null || nm._peers.Count == 0) return false;

            if (nm._setlist.Contains(song.Hash))
            {
                nm.ShowSetlist(); // already there: just show it
            }
            else
            {
                nm._openSetlistOnUpdate = true;
                nm.EditSetlist(Msg.SetlistAdd, song.Hash);
            }
            return true;
        }

        /// <summary>Opens the LAN setlist modal from the music library, without adding a song.</summary>
        public static void OpenSetlist()
        {
            if (Instance == null || Instance._peers.Count == 0) return;
            Instance.ShowSetlist();
        }

        // Clients ask the host, the host applies and tells everyone
        private void EditSetlist(Msg op, HashWrapper hash, int adder = -1, string nick = null)
        {
            if (_mode == NetplayMode.Client)
            {
                if (_peers.Count > 0)
                {
                    string myNick = LocalName();
                    Send(_peers[0], op, op == Msg.SetlistStart ? null : (Action<BinaryWriter>) (w =>
                    {
                        hash.Serialize(w);
                        if (op == Msg.SetlistAdd) w.Write(myNick);
                    }));
                }
                return;
            }

            switch (op)
            {
                case Msg.SetlistAdd:
                    if (_setlist.Contains(hash) || !SongContainer.SongsByHash.ContainsKey(hash) ||
                        (CommonSongs != null && !CommonSongs.Contains(hash)))
                    {
                        return;
                    }

                    _setlist.Add(hash);
                    BroadcastSetlist();

                    if (adder < 0) adder = _myId;
                    nick ??= LocalName();
                    Broadcast(Msg.SetlistAdded, w =>
                    {
                        w.Write(adder);
                        w.Write(nick);
                        hash.Serialize(w);
                    });
                    ToastAdded(adder, nick, hash);
                    return;
                case Msg.SetlistRemove:
                    _setlist.Remove(hash);
                    break;
                case Msg.SetlistStart:
                    if (_setlistPlaying || InSession || _pendingSong != null || _queuedSong != null) return;
                    _setlistPlaying = true;
                    PlayNextFromSetlist();
                    return;
            }

            BroadcastSetlist();
        }

        // Host: announce the next song to everyone (also to itself)
        private void PlayNextFromSetlist()
        {
            _framesByPeer.Clear();
            _remotePlayers.Clear();
            _startReceived = false;

            if (_setlist.Count == 0 || _peers.Count == 0)
            {
                _setlistPlaying = false;
                BroadcastSetlist();
                ToastManager.ToastInformation("LAN: playlist finished");
                return;
            }

            var hash = _setlist[0];
            _setlist.RemoveAt(0);
            BroadcastSetlist();

            var noFail = SettingsManager.Settings.NoFail.Value;
            Broadcast(Msg.Song, w =>
            {
                hash.Serialize(w);
                w.Write((int) noFail);
            });

            _queuedSong = SongContainer.SongsByHash[hash][0];
            ToastManager.ToastInformation($"LAN: next song: {_queuedSong.Name}");
        }

        private void BroadcastSetlist()
        {
            var list = _setlist.ToList();
            bool playing = _setlistPlaying;
            Broadcast(Msg.Setlist, w =>
            {
                w.Write(playing);
                WriteHashes(w, list);
            });
            OnSetlistChanged();
        }

        private void OnSetlistChanged()
        {
            // Only the PC that added a song opens the modal (the others get a notification); an open one is refreshed.
            // Shown from Update, as soon as this PC is in the music library with no other dialog open.
            bool canShow = !_setlistPlaying && _setlist.Count > 0;
            _showSetlist = canShow && (_setlistDialog != null || _openSetlistOnUpdate);
            if (canShow) _openSetlistOnUpdate = false;
            if (!canShow && _setlistDialog != null)
            {
                DialogManager.Instance.ClearDialog();
            }
        }

        // The setlist modal, opened on every PC whenever the setlist changes. False if it can't be shown now.
        private bool ShowSetlist()
        {
            bool ours = _setlistDialog != null;
            if (DialogManager.Instance.IsDialogShowing && !ours) return false; // don't close what the player is doing
            if (GlobalVariables.Instance.CurrentScene != SceneIndex.Menu || MenuManager.Instance == null) return false;

            var top = MenuManager.Instance.CurrentMenu;
            if (top != MenuManager.Menu.MusicLibrary && top != MenuManager.Menu.MainMenu) return false;

            if (ours) DialogManager.Instance.ClearDialog();

            var dialog = _setlistDialog = DialogManager.Instance.ShowList(_setlistPlaying
                ? $"LAN setlist: {_setlist.Count} songs to go"
                : $"LAN setlist: {_setlist.Count} songs");
            var colors = MenuData.Colors;

            for (int i = 0; i < _setlist.Count; i++)
            {
                var hash = _setlist[i];
                if (!SongContainer.SongsByHash.TryGetValue(hash, out var songs)) continue;

                var row = AddRow(dialog);
                AddRowButton(dialog, row, $"{i + 1}. {songs[0].Name} - {songs[0].Artist}", () => { }, false, null, 0);
                var trash = AddRowButton(dialog, row, TrashIcon != null ? "" : "X",
                    () => EditSetlist(Msg.SetlistRemove, hash), false, colors.NavigationRed, ROW_HEIGHT);
                AddIcon(trash.transform, TrashIcon, 15);
            }

            var actions = AddRow(dialog);
            if (!_setlistPlaying && _setlist.Count > 0)
            {
                AddRowButton(dialog, actions, "Start playlist", () => EditSetlist(Msg.SetlistStart, default), true,
                    colors.NavigationGreen, 0);
            }
            AddRowButton(dialog, actions, "Add more songs", () => { }, true, colors.NavigationBlue, 0);
            return true;
        }

        private void ToastAdded(int adder, string nick, HashWrapper hash)
        {
            if (adder == _myId || !SongContainer.SongsByHash.TryGetValue(hash, out var songs)) return;

            ToastManager.ToastInformation($"{nick} added {songs[0].Name} - {songs[0].Artist}");
        }

        private const float ROW_HEIGHT = 75f; // the list dialog button's height

        private static Sprite _trashIcon, _personIcon;
        private static Sprite TrashIcon  => _trashIcon  ??= LoadIcon("AssortedIcons[UIIcons_0]");
        public static Sprite PersonIcon  => _personIcon ??= LoadIcon("ProfileGeneric");

        private static Sprite LoadIcon(string key)
        {
            try
            {
                return Addressables.LoadAssetAsync<Sprite>(key).WaitForCompletion();
            }
            catch (Exception e)
            {
                YargLogger.LogWarning($"Netplay: icon {key} not found: {e.Message}");
                return null;
            }
        }

        // A horizontal row in the list dialog, so buttons can sit side by side
        private static Transform AddRow(ListDialog dialog)
        {
            var row = new GameObject("Row", typeof(RectTransform), typeof(HorizontalLayoutGroup));
            var rect = (RectTransform) row.transform;
            rect.SetParent(dialog.ListContainer, false);
            rect.sizeDelta = new Vector2(0, ROW_HEIGHT);

            var layout = row.GetComponent<HorizontalLayoutGroup>();
            layout.spacing = 10;
            layout.childControlWidth = true;
            layout.childControlHeight = true;
            layout.childForceExpandWidth = false;
            layout.childForceExpandHeight = true;
            return rect;
        }

        // width 0 = share the free space
        private static ColoredButton AddRowButton(ListDialog dialog, Transform row, string text, UnityAction onClick,
            bool closeOnClick, Color? color, float width)
        {
            var button = dialog.AddListButton(text, onClick, closeOnClick);
            button.transform.SetParent(row, false);

            if (!button.TryGetComponent<LayoutElement>(out var layout)) layout = button.gameObject.AddComponent<LayoutElement>();
            layout.minWidth = width;
            layout.preferredWidth = width;
            layout.flexibleWidth = width > 0 ? 0 : 1;

            if (color != null) button.SetBackgroundAndTextColor(color.Value);
            return button;
        }

        /// <summary>Puts an icon over a button/text, inset by <paramref name="padding"/> pixels.</summary>
        public static Image AddIcon(Transform parent, Sprite sprite, float padding)
        {
            if (sprite == null) return null;

            var icon = new GameObject("Icon", typeof(RectTransform), typeof(Image));
            var rect = (RectTransform) icon.transform;
            rect.SetParent(parent, false);
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.one;
            rect.offsetMin = new Vector2(padding, padding);
            rect.offsetMax = new Vector2(-padding, -padding);

            var image = icon.GetComponent<Image>();
            image.sprite = sprite;
            image.preserveAspect = true;
            image.raycastTarget = false;
            return image;
        }

        private void ClearSetlist()
        {
            _setlist.Clear();
            _setlistPlaying = false;
            _showSetlist = false;
            _openSetlistOnUpdate = false;
            _queuedSong = null;
            _pendingSong = null;
            if (_setlistDialog != null) DialogManager.Instance.ClearDialog();
        }

        // Someone left the song: stop the playlist, the rest of the setlist stays
        private void OnSongCancelled()
        {
            _pendingSong = null;
            _queuedSong = null;
            if (_setlistPlaying)
            {
                _setlistPlaying = false;
                if (_mode == NetplayMode.Host) BroadcastSetlist();
            }
        }

        #endregion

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
            if (nm == null || nm._peers.Count == 0 || nm._pendingSong == null) return;

            ref var state = ref GlobalVariables.State;
            if (state.IsPractice || state.IsReplay || state.PlayingAShow || state.CurrentSong != nm._pendingSong) return;

            // Every PC must play at the same speed
            state.SongSpeed = 1f;
            nm._pendingSong = null;
            InSession = true;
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
            // Someone leaving during the wait reloads the scene: stop waiting so nothing is sent for a dead song
            var token = gameManager.GetCancellationTokenOnDestroy();

            var mine = new byte[localPlayers.Count][];
            for (int i = 0; i < localPlayers.Count; i++)
            {
                localPlayers[i].Player.NetIndex = i;
                mine[i] = SerializeFrame(localPlayers[i].ConstructReplayData().Frame);
            }

            if (nm._mode == NetplayMode.Host)
            {
                float deadline = Time.realtimeSinceStartup + HOST_WAIT_TIMEOUT;
                if (await UniTask.WaitUntil(() =>
                    nm._peers.All(p => nm._framesByPeer.ContainsKey(p.Id)) ||
                    Time.realtimeSinceStartup > deadline, cancellationToken: token).SuppressCancellationThrow())
                {
                    return null;
                }

                nm._framesByPeer[nm._myId] = mine;
                var all = nm._framesByPeer.ToList();
                double startAt = Now + START_LEAD;
                nm._startAt = startAt;
                nm.Broadcast(Msg.Start, w =>
                {
                    w.Write(all.Count);
                    foreach (var (peerId, frames) in all)
                    {
                        w.Write(peerId);
                        WriteFrames(w, frames);
                    }
                    w.Write(startAt);
                });
            }
            else if (nm._peers.Count > 0)
            {
                nm.Send(nm._peers[0], Msg.Frames, w => WriteFrames(w, mine));
                if (await UniTask.WaitUntil(() => nm._startReceived || nm._peers.Count == 0,
                    cancellationToken: token).SuppressCancellationThrow())
                {
                    return null;
                }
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

        /// <summary>The local player left the song (pause menu quit or back from the difficulty select): everyone leaves it.</summary>
        public static void SendQuit()
        {
            var nm = Instance;
            if (nm == null || nm._peers.Count == 0 || !(InSession || nm._pendingSong != null)) return;

            nm.Broadcast(Msg.Quit, null);
            nm.OnSongCancelled();
        }

        /// <summary>True in a LAN playlist with songs left: the pause menu offers "Next Song".</summary>
        public static bool HasNextSong => InSession && Instance != null && Instance._setlistPlaying && Instance._setlist.Count > 0;

        /// <summary>Skips to the next setlist song on every PC.</summary>
        public static void SendNext()
        {
            var nm = Instance;
            if (!HasNextSong) return;

            nm.Broadcast(Msg.Next, null);
            nm.LeaveForNextSong();
        }

        // Leaving gameplay ends the session, and the host then announces the next song (see EndSession)
        private void LeaveForNextSong()
        {
            if (!InSession || GlobalVariables.Instance.CurrentScene != SceneIndex.Gameplay) return;

            GlobalVariables.State = PersistentState.Default;
            GlobalVariables.Instance.LoadScene(SceneIndex.Menu);
        }

        // Frames are cleared now, not when the old scene is destroyed, so a fast peer's new frames are not lost
        private void PrepareRestart()
        {
            _restarting = true;
            _remotePlayers.Clear();
            _framesByPeer.Clear();
            _peerClocks.Clear();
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

            Instance._remotePlayers.Clear();
            Instance._framesByPeer.Clear();
            Instance._peerClocks.Clear();
            Instance._startReceived = false;
            Instance._gameManager = null;

            // The song ended: on to the next one (players still on the score screen join when they leave it)
            if (wasInSession && Instance._mode == NetplayMode.Host && Instance._setlistPlaying)
            {
                Instance.PlayNextFromSetlist();
            }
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

        /// <summary>The input time the PC owning a remote player has reached; its inputs up to then have all arrived (TCP keeps order).</summary>
        public static bool TryGetPeerClock(int peerId, out double time)
        {
            time = 0;
            return Instance != null && Instance._peerClocks.TryGetValue(peerId, out time);
        }

        // LateUpdate: after every player's Update, so inputs queued this frame (mic included) are sent before the clock
        private void LateUpdate()
        {
            var gm = _gameManager;
            if (!InSession || gm == null || !gm.Started || _peers.Count == 0) return;

            int peerId = _myId;
            double time = gm.InputTime;
            Broadcast(Msg.Clock, w =>
            {
                w.Write(peerId);
                w.Write(time);
            });
        }

        // Monotonic and high resolution, unlike DateTime.Now (15 ms steps on Windows, and PC clocks can be seconds apart)
        private static double Now => System.Diagnostics.Stopwatch.GetTimestamp() / (double) System.Diagnostics.Stopwatch.Frequency;

        private void SyncClock()
        {
            if (_mode != NetplayMode.Client || _peers.Count == 0) return;

            lock (_clockLock) _bestPingRtt = double.MaxValue;
            for (int i = 0; i < PING_COUNT; i++)
            {
                double now = Now;
                Send(_peers[0], Msg.Ping, w => w.Write(now));
            }
        }

        // Reader thread. Keeps the ping with the shortest round trip: its half-way point is the most accurate
        private void OnPong(byte[] data, double received)
        {
            double sent = BitConverter.ToDouble(data, 0);
            double hostTime = BitConverter.ToDouble(data, 8);
            double rtt = received - sent;
            lock (_clockLock)
            {
                if (rtt >= _bestPingRtt) return;
                _bestPingRtt = rtt;
                _hostOffset = hostTime - (sent + received) / 2;
            }
        }

        /// <summary>Waits for the start time the host chose, so every PC starts the song at the same moment.</summary>
        public static async UniTask WaitForStart(CancellationToken token)
        {
            var nm = Instance;
            if (!InSession || nm == null) return;

            double target;
            lock (nm._clockLock) target = nm._startAt - nm._hostOffset;
            // shortcut: checked once per frame, so PCs can still differ by up to one frame (~7-16 ms); spin-wait if that is ever audible
            await UniTask.WaitUntil(() => Now >= target, cancellationToken: token);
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

        private static List<HashWrapper> ReadHashes(BinaryReader reader)
        {
            int count = reader.ReadInt32();
            var list = new List<HashWrapper>(count);
            for (int i = 0; i < count; i++)
            {
                list.Add(HashWrapper.Deserialize(reader.BaseStream));
            }
            return list;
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
