using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using VRage.GameServices;

namespace SETestKit.Testing
{
    /// <summary>
    /// Local TCP hub (on the server) and client link (on joined players) carrying Space Engineers P2P packets,
    /// lobby metadata/membership, and the lockstep tick barrier.
    /// </summary>
    internal static class Network
    {
        internal const ulong LobbyId = 109775240917157888UL;

        enum Tag : byte
        {
            Hello = 1,
            Welcome = 2,
            P2P = 3,
            LobbyJoin = 4,
            LobbyLeave = 5,
            LobbyState = 6,
            LobbyData = 7,
            LobbyMember = 8,
            ServerConnect = 9,
            ServerConnected = 10,
            Wake = 11,
            Step = 12,
            StepDone = 13,
            Chat = 14,
        }

        internal static bool Active;
        internal static bool IsServer;
        internal static bool Dedicated;
        internal static bool ServerIsDedicated;
        internal static ulong UserId = Engine.PlayerId;
        internal static string UserName = "Player";
        internal static ulong ServerId = Engine.PlayerId;
        internal static bool ServerAlive = true;
        internal static long ServerSimTicks;

        internal static Action<VRage.Game.MyObjectBuilder_World, Sandbox.Engine.Multiplayer.MyMultiplayerBase> OnWorldReceived;

        internal static readonly LocalPeer2Peer Peer = new LocalPeer2Peer();
        internal static readonly LocalLobby Lobby = new LocalLobby();
        internal static readonly LocalGameServer GameServer = new LocalGameServer();

        static readonly ConcurrentQueue<Action> Callbacks = new ConcurrentQueue<Action>();
        static readonly ConcurrentDictionary<ulong, string> Names = new ConcurrentDictionary<ulong, string>();
        static readonly object HubLock = new object();

        // Server hub state
        static TcpListener listener;
        static readonly List<PeerLink> peers = new List<PeerLink>();
        static readonly Dictionary<string, string> lobbyData = new Dictionary<string, string>();
        static readonly List<ulong> lobbyMembers = new List<ulong>();
        static readonly AutoResetEvent serverWake = new AutoResetEvent(false);
        static volatile int drainTicks;
        static bool hubStopped;

        // Client link state
        static TcpClient clientSocket;
        static BinaryWriter clientOut;
        static readonly object clientWriteLock = new object();
        static readonly AutoResetEvent clientStep = new AutoResetEvent(false);
        static Action<bool, IMyLobby, MyLobbyStatusCode> pendingLobbyJoin;
        static Action<VRage.Network.JoinResult> pendingServerConnect;
        static bool leaving;

        sealed class PeerLink
        {
            internal ulong SteamId;
            internal string Name;
            internal TcpClient Socket;
            internal BinaryWriter Writer;
            internal readonly object WriteLock = new object();
            internal volatile bool Alive = true;
            internal volatile bool Stopped;
            internal volatile bool Busy = true;
            internal volatile bool InLobby;
            internal readonly ManualResetEventSlim Done = new ManualResetEventSlim(false);
        }

        internal static void Configure(ulong userId, string userName, bool dedicated)
        {
            UserId = userId;
            UserName = userName;
            Dedicated = dedicated;
            Names[userId] = userName;
        }

        internal static string NameOf(ulong id)
        {
            string name;
            return Names.TryGetValue(id, out name) ? name : "Player" + id;
        }

        internal static void Enqueue(Action callback)
        {
            Callbacks.Enqueue(callback);
        }

        internal static void PumpCallbacks()
        {
            Action callback;
            while (Callbacks.TryDequeue(out callback))
                callback();
        }

        // ---- Server hub -------------------------------------------------------------------------

        internal static void StartServer(bool dedicated, string portFile)
        {
            Stop();
            Active = true;
            IsServer = true;
            Dedicated = dedicated;
            ServerId = UserId;
            hubStopped = false;
            Names[UserId] = UserName;
            Peer.Reset();
            Lobby.Reset(LobbyId, UserId);
            lock (HubLock)
            {
                lobbyData.Clear();
                lobbyMembers.Clear();
                lobbyMembers.Add(UserId);
            }
            Lobby.AddMemberLocal(UserId);

            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            File.WriteAllText(portFile, (dedicated ? "dedicated " : "hosted ") + ((IPEndPoint)listener.LocalEndpoint).Port);

            var accept = new Thread(AcceptLoop) { IsBackground = true, Name = "NetHubAccept" };
            accept.Start();
        }

        internal static bool HasWork()
        {
            if (drainTicks > 0)
                return true;
            lock (HubLock)
                for (int i = 0; i < peers.Count; i++)
                    if (peers[i].Alive && peers[i].Busy)
                        return true;
            return false;
        }

        internal static void WaitWake(int ms)
        {
            if (!HasWork())
                serverWake.WaitOne(ms);
        }

        internal static void StepClients(long simTicks)
        {
            if (drainTicks > 0)
                drainTicks--;
            List<PeerLink> active;
            lock (HubLock)
            {
                peers.RemoveAll(p => !p.Alive);
                if (peers.Count == 0)
                    return;
                active = peers.ToList();
            }
            foreach (PeerLink peer in active)
            {
                peer.Done.Reset();
                SendFrame(peer, Tag.Step, w =>
                {
                    w.Write(simTicks);
                    w.Write(Clock.UtcNow.Ticks);
                });
            }
            foreach (PeerLink peer in active)
            {
                while (peer.Alive && !peer.Done.Wait(50))
                {
                }
            }
        }

        static void AcceptLoop()
        {
            while (!hubStopped)
            {
                TcpClient socket;
                try { socket = listener.AcceptTcpClient(); }
                catch (SocketException) { break; }
                catch (ObjectDisposedException) { break; }

                socket.NoDelay = true;
                var thread = new Thread(() => ServePeer(socket)) { IsBackground = true, Name = "NetHubPeer" };
                thread.Start();
            }
        }

        static void ServePeer(TcpClient socket)
        {
            PeerLink peer = null;
            try
            {
                NetworkStream stream = socket.GetStream();
                var reader = new BinaryReader(stream, Encoding.UTF8, true);
                var writer = new BinaryWriter(stream, Encoding.UTF8, true);

                Tag first = (Tag)reader.ReadByte();
                int len = reader.ReadInt32();
                byte[] payload = ReadExact(reader, len);
                if (first != Tag.Hello)
                    return;

                ulong steamId;
                string name;
                using (var mr = new BinaryReader(new MemoryStream(payload), Encoding.UTF8))
                {
                    steamId = mr.ReadUInt64();
                    name = mr.ReadString();
                }

                Names[steamId] = name;
                peer = new PeerLink { SteamId = steamId, Name = name, Socket = socket, Writer = writer, Busy = true };
                SendFrame(peer, Tag.Welcome, w =>
                {
                    w.Write(Dedicated);
                    w.Write(ServerId);
                    w.Write(LobbyId);
                });

                lock (HubLock)
                    peers.Add(peer);
                serverWake.Set();

                while (!hubStopped && peer.Alive)
                {
                    int b = stream.ReadByte();
                    if (b < 0)
                        break;
                    Tag tag = (Tag)b;
                    int size = reader.ReadInt32();
                    byte[] body = ReadExact(reader, size);
                    HandleFromPeer(peer, tag, body);
                }
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
            finally
            {
                if (peer != null && !peer.Stopped)
                {
                    peer.Alive = false;
                    peer.Busy = false;
                    peer.Done.Set();
                    bool wasInLobby;
                    lock (HubLock)
                    {
                        peers.Remove(peer);
                        wasInLobby = peer.InLobby && lobbyMembers.Remove(peer.SteamId);
                        peer.InLobby = false;
                    }
                    if (wasInLobby)
                    {
                        BroadcastLobbyMember(peer.SteamId, peer.Name, MyChatMemberStateChangeEnum.Disconnected, peer.SteamId);
                        Enqueue(() => Lobby.ApplyMemberChange(peer.SteamId, MyChatMemberStateChangeEnum.Disconnected));
                    }
                    if (Dedicated)
                        Enqueue(() => Peer.RaiseConnectionFailed(peer.SteamId, "Disconnected"));
                    drainTicks = Math.Max(drainTicks, 15);
                    serverWake.Set();
                }
                try { socket.Close(); } catch { }
            }
        }

        static void HandleFromPeer(PeerLink peer, Tag tag, byte[] body)
        {
            switch (tag)
            {
                case Tag.Chat:
                    Chat(body);
                    break;
                case Tag.P2P:
                {
                    ulong dest;
                    int channel;
                    byte[] data;
                    using (var mr = new BinaryReader(new MemoryStream(body), Encoding.UTF8))
                    {
                        dest = mr.ReadUInt64();
                        channel = mr.ReadInt32();
                        int count = mr.ReadInt32();
                        data = mr.ReadBytes(count);
                    }
                    if (dest == ServerId)
                        Peer.Enqueue(peer.SteamId, channel, data);
                    else
                        SendP2PToPeer(dest, peer.SteamId, channel, data);
                    break;
                }
                case Tag.LobbyJoin:
                {
                    KeyValuePair<string, string>[] snapshotData;
                    KeyValuePair<ulong, string>[] snapshotMembers;
                    lock (HubLock)
                    {
                        peer.InLobby = true;
                        if (!lobbyMembers.Contains(peer.SteamId))
                            lobbyMembers.Add(peer.SteamId);
                        snapshotData = lobbyData.ToArray();
                        snapshotMembers = lobbyMembers.Select(id => new KeyValuePair<ulong, string>(id, NameOf(id))).ToArray();
                    }
                    SendFrame(peer, Tag.LobbyState, w =>
                    {
                        w.Write(ServerId);
                        w.Write(snapshotData.Length);
                        foreach (var kv in snapshotData)
                        {
                            w.Write(kv.Key);
                            w.Write(kv.Value);
                        }
                        w.Write(snapshotMembers.Length);
                        foreach (var m in snapshotMembers)
                        {
                            w.Write(m.Key);
                            w.Write(m.Value);
                        }
                    });
                    BroadcastLobbyMember(peer.SteamId, peer.Name, MyChatMemberStateChangeEnum.Entered, peer.SteamId);
                    Enqueue(() => Lobby.ApplyMemberChange(peer.SteamId, MyChatMemberStateChangeEnum.Entered));
                    peer.Busy = true;
                    serverWake.Set();
                    break;
                }
                case Tag.LobbyLeave:
                {
                    bool removed;
                    lock (HubLock)
                    {
                        removed = peer.InLobby && lobbyMembers.Remove(peer.SteamId);
                        peer.InLobby = false;
                    }
                    if (removed)
                    {
                        BroadcastLobbyMember(peer.SteamId, peer.Name, MyChatMemberStateChangeEnum.Left, peer.SteamId);
                        Enqueue(() => Lobby.ApplyMemberChange(peer.SteamId, MyChatMemberStateChangeEnum.Left));
                    }
                    drainTicks = Math.Max(drainTicks, 15);
                    serverWake.Set();
                    break;
                }
                case Tag.ServerConnect:
                {
                    Enqueue(() => Peer.RaiseSessionRequest(peer.SteamId));
                    SendFrame(peer, Tag.ServerConnected, w => { });
                    peer.Busy = true;
                    serverWake.Set();
                    break;
                }
                case Tag.Wake:
                {
                    peer.Busy = true;
                    serverWake.Set();
                    break;
                }
                case Tag.StepDone:
                {
                    bool busy = body.Length > 0 && body[0] != 0;
                    peer.Busy = busy;
                    peer.Done.Set();
                    break;
                }
            }
        }

        internal static void ServerSetLobbyData(string key, string value)
        {
            if (!IsServer)
                return;
            List<PeerLink> copy;
            lock (HubLock)
            {
                lobbyData[key] = value ?? "";
                copy = peers.Where(p => p.Alive && p.InLobby).ToList();
            }
            foreach (PeerLink peer in copy)
                SendFrame(peer, Tag.LobbyData, w => { w.Write(key); w.Write(value ?? ""); });
        }

        /// <summary>A chat message goes to everyone in the lobby, its sender too: that is how the sender sees it.</summary>
        internal static void SendChat(string text, byte channel, long target)
        {
            byte[] body = Build(w => { w.Write(UserId); w.Write(text); w.Write(channel); w.Write(target); });
            if (IsServer)
                Chat(body);
            else
                SendClientFrame(Tag.Chat, w => w.Write(body));
        }

        static void Chat(byte[] body)
        {
            List<PeerLink> copy;
            lock (HubLock)
                copy = peers.Where(p => p.Alive && p.InLobby).ToList();
            foreach (PeerLink peer in copy)
                SendFrame(peer, Tag.Chat, w => w.Write(body));
            Enqueue(() => Lobby.Hear(body));
        }

        static void BroadcastLobbyMember(ulong steamId, string name, MyChatMemberStateChangeEnum change, ulong except)
        {
            List<PeerLink> copy;
            lock (HubLock)
                copy = peers.Where(p => p.Alive && p.InLobby && p.SteamId != except).ToList();
            foreach (PeerLink peer in copy)
                SendFrame(peer, Tag.LobbyMember, w =>
                {
                    w.Write(steamId);
                    w.Write(name);
                    w.Write((byte)change);
                });
        }

        static void SendP2PToPeer(ulong dest, ulong sender, int channel, byte[] data)
        {
            PeerLink target = null;
            lock (HubLock)
                target = peers.FirstOrDefault(p => p.Alive && p.SteamId == dest);
            if (target != null)
                SendFrame(target, Tag.P2P, w =>
                {
                    w.Write(sender);
                    w.Write(channel);
                    w.Write(data.Length);
                    w.Write(data);
                });
        }

        // ---- Client link ------------------------------------------------------------------------

        internal static void ConnectClient(int port)
        {
            Stop();
            Active = true;
            IsServer = false;
            ServerAlive = true;
            ServerSimTicks = 0;
            clientStep.Reset();
            leaving = false;
            Peer.Reset();

            clientSocket = new TcpClient();
            clientSocket.NoDelay = true;
            clientSocket.Connect(IPAddress.Loopback, port);
            NetworkStream stream = clientSocket.GetStream();
            var reader = new BinaryReader(stream, Encoding.UTF8, true);
            clientOut = new BinaryWriter(stream, Encoding.UTF8, true);

            SendClientFrame(Tag.Hello, w =>
            {
                w.Write(UserId);
                w.Write(UserName);
            });

            Tag reply = (Tag)reader.ReadByte();
            int len = reader.ReadInt32();
            byte[] payload = ReadExact(reader, len);
            if (reply != Tag.Welcome)
                throw new InvalidOperationException("unexpected welcome frame: " + reply);
            using (var mr = new BinaryReader(new MemoryStream(payload), Encoding.UTF8))
            {
                ServerIsDedicated = mr.ReadBoolean();
                ServerId = mr.ReadUInt64();
                ulong lobbyId = mr.ReadUInt64();
                Lobby.Reset(lobbyId, ServerId);
            }

            TcpClient mine = clientSocket;
            var thread = new Thread(() => ClientReadLoop(mine, stream, reader)) { IsBackground = true, Name = "NetClientRead" };
            thread.Start();
        }

        static void ClientReadLoop(TcpClient mine, NetworkStream stream, BinaryReader reader)
        {
            try
            {
                while (!leaving)
                {
                    int b = stream.ReadByte();
                    if (b < 0)
                        break;
                    Tag tag = (Tag)b;
                    int size = reader.ReadInt32();
                    byte[] body = ReadExact(reader, size);
                    HandleFromServer(tag, body);
                }
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
            finally
            {
                if (mine == clientSocket)   // not when it left, and may be somewhere else by now
                {
                    ServerAlive = false;
                    clientStep.Set();
                }
            }
        }

        static void HandleFromServer(Tag tag, byte[] body)
        {
            switch (tag)
            {
                case Tag.Chat:
                    Enqueue(() => Lobby.Hear(body));
                    break;
                case Tag.P2P:
                {
                    using (var mr = new BinaryReader(new MemoryStream(body), Encoding.UTF8))
                    {
                        ulong sender = mr.ReadUInt64();
                        int channel = mr.ReadInt32();
                        int count = mr.ReadInt32();
                        byte[] data = mr.ReadBytes(count);
                        Peer.Enqueue(sender, channel, data);
                    }
                    break;
                }
                case Tag.LobbyState:
                {
                    var data = new Dictionary<string, string>();
                    var members = new List<ulong>();
                    ulong owner;
                    using (var mr = new BinaryReader(new MemoryStream(body), Encoding.UTF8))
                    {
                        owner = mr.ReadUInt64();
                        int kvCount = mr.ReadInt32();
                        for (int i = 0; i < kvCount; i++)
                            data[mr.ReadString()] = mr.ReadString();
                        int memCount = mr.ReadInt32();
                        for (int i = 0; i < memCount; i++)
                        {
                            ulong id = mr.ReadUInt64();
                            string name = mr.ReadString();
                            Names[id] = name;
                            members.Add(id);
                        }
                    }
                    Enqueue(() =>
                    {
                        Lobby.ApplySnapshot(owner, data, members);
                        var cb = pendingLobbyJoin;
                        pendingLobbyJoin = null;
                        cb?.Invoke(true, Lobby, MyLobbyStatusCode.Success);
                    });
                    break;
                }
                case Tag.LobbyData:
                {
                    string key, value;
                    using (var mr = new BinaryReader(new MemoryStream(body), Encoding.UTF8))
                    {
                        key = mr.ReadString();
                        value = mr.ReadString();
                    }
                    Enqueue(() => Lobby.ApplyData(key, value));
                    break;
                }
                case Tag.LobbyMember:
                {
                    ulong id;
                    string name;
                    MyChatMemberStateChangeEnum change;
                    using (var mr = new BinaryReader(new MemoryStream(body), Encoding.UTF8))
                    {
                        id = mr.ReadUInt64();
                        name = mr.ReadString();
                        change = (MyChatMemberStateChangeEnum)mr.ReadByte();
                    }
                    Names[id] = name;
                    Enqueue(() => Lobby.ApplyMemberChange(id, change));
                    break;
                }
                case Tag.ServerConnected:
                {
                    Enqueue(() =>
                    {
                        var cb = pendingServerConnect;
                        pendingServerConnect = null;
                        cb?.Invoke(VRage.Network.JoinResult.OK);
                    });
                    break;
                }
                case Tag.Step:
                {
                    ServerSimTicks = BitConverter.ToInt64(body, 0);
                    Clock.Follow(new DateTime(BitConverter.ToInt64(body, 8), DateTimeKind.Utc));
                    clientStep.Set();
                    break;
                }
            }
        }

        internal static void ClientJoinLobby(ulong lobbyId, Action<bool, IMyLobby, MyLobbyStatusCode> done)
        {
            pendingLobbyJoin = done;
            SendClientFrame(Tag.LobbyJoin, w => w.Write(lobbyId));
        }

        internal static void ClientLeaveLobby(ulong lobbyId)
        {
            if (Active && !IsServer && ServerAlive)
                SendClientFrame(Tag.LobbyLeave, w => w.Write(lobbyId));
        }

        internal static void ClientConnectServer(Action<VRage.Network.JoinResult> done)
        {
            pendingServerConnect = done;
            SendClientFrame(Tag.ServerConnect, w => w.Write(UserId));
        }

        internal static void ClientWake()
        {
            if (Active && !IsServer && ServerAlive)
                SendClientFrame(Tag.Wake, w => { });
        }

        internal static bool ClientWaitStep(int ms)
        {
            return clientStep.WaitOne(ms);
        }

        internal static void ClientStepDone(bool busy)
        {
            if (Active && !IsServer && ServerAlive)
                SendClientFrame(Tag.StepDone, w => w.Write(busy));
        }

        internal static bool SendP2P(ulong remoteUser, byte[] data, int byteCount, int channel)
        {
            if (!Active)
                return false;
            if (IsServer)
            {
                SendP2PToPeer(remoteUser, ServerId, channel, Slice(data, byteCount));
                return true;
            }
            if (!ServerAlive)
                return false;
            SendClientFrame(Tag.P2P, w =>
            {
                w.Write(remoteUser);
                w.Write(channel);
                w.Write(byteCount);
                w.Write(data, 0, byteCount);
            });
            return true;
        }

        internal static void Stop()
        {
            leaving = true;
            hubStopped = true;
            Active = false;
            try { listener?.Stop(); } catch { }
            listener = null;
            lock (HubLock)
            {
                foreach (PeerLink peer in peers)
                {
                    peer.Stopped = true;
                    peer.Alive = false;
                    peer.Done.Set();
                    try { peer.Socket.Close(); } catch { }
                }
                peers.Clear();
            }
            try { clientSocket?.Close(); } catch { }
            clientSocket = null;
            clientOut = null;
            Callbacks.Clear();
            drainTicks = 0;
            pendingLobbyJoin = null;
            pendingServerConnect = null;
        }

        // ---- Framing helpers --------------------------------------------------------------------

        static byte[] Slice(byte[] data, int count)
        {
            if (data.Length == count)
                return data;
            var copy = new byte[count];
            Buffer.BlockCopy(data, 0, copy, 0, count);
            return copy;
        }

        static byte[] ReadExact(BinaryReader reader, int count)
        {
            if (count == 0)
                return Array.Empty<byte>();
            var buffer = new byte[count];
            int offset = 0;
            while (offset < count)
            {
                int read = reader.Read(buffer, offset, count - offset);
                if (read <= 0)
                    throw new EndOfStreamException();
                offset += read;
            }
            return buffer;
        }

        static void SendFrame(PeerLink peer, Tag tag, Action<BinaryWriter> write)
        {
            byte[] payload = Build(write);
            lock (peer.WriteLock)
            {
                if (!peer.Alive)
                    return;
                try
                {
                    peer.Writer.Write((byte)tag);
                    peer.Writer.Write(payload.Length);
                    if (payload.Length > 0)
                        peer.Writer.Write(payload);
                    peer.Writer.Flush();
                }
                catch (IOException) { peer.Alive = false; peer.Done.Set(); }
                catch (ObjectDisposedException) { peer.Alive = false; peer.Done.Set(); }
            }
        }

        static void SendClientFrame(Tag tag, Action<BinaryWriter> write)
        {
            byte[] payload = Build(write);
            lock (clientWriteLock)
            {
                if (clientOut == null || !ServerAlive)
                    return;
                try
                {
                    clientOut.Write((byte)tag);
                    clientOut.Write(payload.Length);
                    if (payload.Length > 0)
                        clientOut.Write(payload);
                    clientOut.Flush();
                }
                catch (IOException) { ServerAlive = false; }
                catch (ObjectDisposedException) { ServerAlive = false; }
            }
        }

        static byte[] Build(Action<BinaryWriter> write)
        {
            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, true))
            {
                write(bw);
                bw.Flush();
                return ms.ToArray();
            }
        }
    }
}
