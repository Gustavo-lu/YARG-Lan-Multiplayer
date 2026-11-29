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

        private readonly ConcurrentQueue<(Peer From, Msg Type, byte[] Data)> _inbox = new();
        private readonly List<Peer> _peers = new(); // host: its clients, client: only the host

        private NetplayMode             _mode;
        private TcpListener             _listener;
        private CancellationTokenSource _cancel;
        private int                     _myId;
        private int                     _nextPeerId;

        // Session state
        private readonly Dictionary<int, byte[][]>               _framesByPeer = new();
        private readonly Dictionary<(int, int), BasePlayer> _remotePlayers = new();
        private bool        _startReceived;
        private SongEntry   _pendingSong;
        private float       _hostSpeed = 1f;
        private GameManager _gameManager;
        private bool        _applyingRemotePause;
        private bool        _settingsDirty = true;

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
            _mode = settings.NetplayModeSetting.Value;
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

                ToastManager.ToastInformation($"LAN: hosting on port {port}");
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
                    YargLogger.LogFormatInfo("Netplay: peer {0} disconnected ({1})", peer.Id, e.Message);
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
                YargLogger.LogFormatWarning("Netplay: send to peer {0} failed: {1}", peer.Id, e.Message);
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
                    break;

                case Msg.Welcome:
                    _myId = reader.ReadInt32();
                    break;

                case Msg.Song:
                    OnSongMessage(reader);
                    break;

                case Msg.Frames:
                    if (_mode == NetplayMode.Host && InSession)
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

            _pendingSong = songs[0];
            _hostSpeed = speed;
            // The fail rules must match on every PC or the band would fail on one machine only
            SettingsManager.Settings.NoFail.Value = noFail;

            GlobalVariables.State = PersistentState.Default;
            GlobalVariables.State.CurrentSong = _pendingSong;
            MenuManager.Instance.PushMenu(MenuManager.Menu.DifficultySelect);
            ToastManager.ToastInformation($"LAN: host picked {_pendingSong.Name}, choose your instrument");
        }

        #endregion

        #region Session API (called by the game)

        /// <summary>
        /// Called by the difficulty select right before loading gameplay.
        /// </summary>
        public static void OnSongChosen()
        {
            var nm = Instance;
            if (nm == null) return;

            ref var state = ref GlobalVariables.State;
            if (nm._mode == NetplayMode.Host && nm._peers.Count > 0 &&
                !state.IsPractice && !state.IsReplay && !state.PlayingAShow)
            {
                nm._framesByPeer.Clear();
                nm._remotePlayers.Clear();
                InSession = true;

                var song = state.CurrentSong;
                float speed = state.SongSpeed;
                var noFail = SettingsManager.Settings.NoFail.Value;
                nm.Broadcast(Msg.Song, w =>
                {
                    song.Hash.Serialize(w);
                    w.Write(speed);
                    w.Write((int) noFail);
                });
            }
            else if (nm._mode == NetplayMode.Client && nm._peers.Count > 0 &&
                nm._pendingSong != null && state.CurrentSong == nm._pendingSong)
            {
                state.SongSpeed = nm._hostSpeed;
                nm._remotePlayers.Clear();
                nm._pendingSong = null;
                InSession = true;
            }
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

        public static void EndSession()
        {
            InSession = false;
            if (Instance == null) return;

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
