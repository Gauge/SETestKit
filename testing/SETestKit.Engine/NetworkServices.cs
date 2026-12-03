using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using VRage;
using VRage.GameServices;
using VRage.Network;

namespace SETestKit.Testing
{
    /// <summary>Local in-process implementations of Space Engineers' game networking services.</summary>
    internal static class NetworkServices
    {
        internal static void Register()
        {
            var game = Idle.Of<IMyGameService>(
                ("get_UserId", a => Network.UserId),
                ("set_UserId", a => { Network.UserId = (ulong)a[0]; return null; }),
                ("OnlineUserId", a => Network.UserId),
                ("UserName", a => Network.UserName),
                ("OnlineName", a => Network.UserName),
                ("ServiceName", a => "Local"),
                ("ServiceDisplayName", a => "Local"),
                ("PlatformIcon", a => '\ue030'),
                ("IsActive", a => true),
                ("IsOnline", a => Network.Active),
                ("GetPersonaName", a => Network.NameOf((ulong)a[0])),
                ("GetAuthSessionTicket", a =>
                {
                    a[0] = 1u;
                    byte[] buf = (byte[])a[1];
                    uint len = (uint)Math.Min(16, buf?.Length ?? 0);
                    for (int i = 0; i < len; i++)
                        buf[i] = (byte)(i + 1);
                    a[2] = len;
                    return true;
                }),
                ("Update", a => { Network.PumpCallbacks(); return null; })
            );

            var chat = Idle.Of<IMyNetworkingChat>(
                ("IsTextChatAvailable", a => true),
                ("IsCrossTextChatAvailable", a => true),
                ("IsTextChatAvailableForUserId", a => true),
                ("GetChatMaxMessageSize", a => 200)
            );
            var invite = Idle.Of<IMyNetworkingInvite>();
            var networking = Idle.Of<IMyNetworking>(
                ("ServiceName", a => "Local"),
                ("ProductName", a => "SpaceEngineers"),
                ("Peer2Peer", a => Network.Peer),
                ("Chat", a => chat),
                ("Invite", a => invite)
            );

            var lobbies = Idle.Of<IMyLobbyDiscovery>(
                ("Supported", a => true),
                ("FriendSupport", a => true),
                ("ContinueToLobbySupported", a => true),
                ("CreateLobby", a =>
                {
                    if (a.Length == 1)
                        return Network.Lobby;
                    var type = (MyLobbyType)a[0];
                    uint max = (uint)a[1];
                    var done = (MyLobbyCreated)a[2];
                    Network.Lobby.LobbyType = type;
                    Network.Lobby.MemberLimit = (int)max;
                    // MyMultiplayer.HostLobby assigns MyMultiplayer.Static after new MyMultiplayerLobby(...) returns,
                    // so the created callback must fire on the following MyGameService.Update().
                    Network.Enqueue(() => done?.Invoke(Network.Lobby, true, MyLobbyStatusCode.Success));
                    return null;
                }),
                ("JoinLobby", a =>
                {
                    ulong id = (ulong)a[0];
                    var done = (MyJoinResponseDelegate)a[1];
                    Network.ClientJoinLobby(id, (ok, lobby, code) => done?.Invoke(ok, lobby, code));
                    return null;
                })
            );

            var servers = Idle.Of<IMyServerDiscovery>(
                ("ServiceName", a => "Local"),
                ("LANSupport", a => true),
                ("DedicatedSupport", a => true),
                ("Connect", a =>
                {
                    var done = (Action<JoinResult>)a[1];
                    Network.ClientConnectServer(done);
                    return true;
                }),
                ("Disconnect", a => null)
            );

            MyServiceManager.Instance.AddService(game);
            MyServiceManager.Instance.AddService(networking);
            MyServiceManager.Instance.AddService(lobbies);
            MyServiceManager.Instance.AddService(servers);
            MyServiceManager.Instance.AddService<IMyGameServer>(Network.GameServer);
        }
    }

    internal sealed class LocalPeer2Peer : IMyPeer2Peer
    {
        struct Packet
        {
            internal ulong Sender;
            internal byte[] Data;
        }

        readonly ConcurrentDictionary<int, ConcurrentQueue<Packet>> queues = new ConcurrentDictionary<int, ConcurrentQueue<Packet>>();

        public int MTUSize => 1200;
        public int NetworkUpdateLatency => 1;
        public string DetailedStats => "";
        public IEnumerable<(string Name, double Value)> Stats => Enumerable.Empty<(string, double)>();
        public IEnumerable<(string Client, IEnumerable<(string Stat, double Value)> Stats)> ClientStats =>
            Enumerable.Empty<(string, IEnumerable<(string, double)>)>();

        public event Action<ulong> SessionRequest;
        public event Action<ulong, string> ConnectionFailed;

        internal void Reset()
        {
            queues.Clear();
        }

        internal void Enqueue(ulong sender, int channel, byte[] data)
        {
            queues.GetOrAdd(channel, _ => new ConcurrentQueue<Packet>()).Enqueue(new Packet { Sender = sender, Data = data });
        }

        internal void RaiseSessionRequest(ulong peer) { SessionRequest?.Invoke(peer); }
        internal void RaiseConnectionFailed(ulong peer, string reason) { ConnectionFailed?.Invoke(peer, reason); }

        public bool AcceptSession(ulong remotePeerId) { return true; }
        public bool CloseSession(ulong remotePeerId)
        {
            if (Network.Active)
                Sandbox.Engine.Networking.MyNetworkWriter.SendAll();
            return true;
        }
        public void SetServer(bool server) { }
        public void BeginFrameProcessing() { }
        public void EndFrameProcessing() { }
        public void SignalServerJoined() { }

        public bool SendPacket(ulong remoteUser, byte[] data, int byteCount, MyP2PMessageEnum msgType, int channel)
        {
            return Network.SendP2P(remoteUser, data, byteCount, channel);
        }

        public bool IsPacketAvailable(out uint msgSize, int channel)
        {
            ConcurrentQueue<Packet> q;
            Packet pkt;
            if (queues.TryGetValue(channel, out q) && q.TryPeek(out pkt))
            {
                msgSize = (uint)pkt.Data.Length;
                return true;
            }
            msgSize = 0;
            return false;
        }

        public bool ReadPacket(byte[] buffer, ref uint dataSize, out ulong remoteUser, int channel)
        {
            ConcurrentQueue<Packet> q;
            Packet pkt;
            if (queues.TryGetValue(channel, out q) && q.TryDequeue(out pkt))
            {
                int len = Math.Min(buffer.Length, pkt.Data.Length);
                Buffer.BlockCopy(pkt.Data, 0, buffer, 0, len);
                dataSize = (uint)len;
                remoteUser = pkt.Sender;
                return true;
            }
            dataSize = 0;
            remoteUser = 0;
            return false;
        }

        public bool GetSessionState(ulong remoteUser, ref MyP2PSessionState state)
        {
            state.ConnectionActive = Network.Active && (Network.IsServer || Network.ServerAlive);
            state.UsingRelay = false;
            return state.ConnectionActive;
        }
    }

    internal sealed class LocalLobby : IMyLobby
    {
        readonly Dictionary<string, string> data = new Dictionary<string, string>();
        readonly List<ulong> members = new List<ulong>();

        public ulong LobbyId { get; private set; }
        public bool IsValid { get; private set; }
        public ulong OwnerId { get; private set; }
        public MyLobbyType LobbyType { get; set; } = MyLobbyType.Public;
        public ConnectionStrategy ConnectionStrategy => ConnectionStrategy.Normal;
        public int MemberCount => members.Count;
        public int MemberLimit { get; set; } = 16;
        public IEnumerable<ulong> MemberList => members.ToArray();

        public event KickedDelegate OnKicked;
        public event MyLobbyDataUpdated OnDataReceived;
        public event MessageReceivedDelegate OnChatReceived;
        public event MyLobbyChatUpdated OnChatUpdated;

        internal void Reset(ulong lobbyId, ulong ownerId)
        {
            LobbyId = lobbyId;
            OwnerId = ownerId;
            IsValid = true;
            data.Clear();
            members.Clear();
        }

        internal void AddMemberLocal(ulong id)
        {
            if (!members.Contains(id))
                members.Add(id);
        }

        internal void ApplySnapshot(ulong ownerId, Dictionary<string, string> kv, List<ulong> list)
        {
            OwnerId = ownerId;
            IsValid = true;
            data.Clear();
            foreach (var pair in kv)
                data[pair.Key] = pair.Value;
            members.Clear();
            members.AddRange(list);
        }

        internal void ApplyData(string key, string value)
        {
            data[key] = value;
            OnDataReceived?.Invoke(true, this, OwnerId);
        }

        internal void ApplyMemberChange(ulong id, MyChatMemberStateChangeEnum change)
        {
            if (change == MyChatMemberStateChangeEnum.Entered)
            {
                if (!members.Contains(id))
                    members.Add(id);
            }
            else
                members.Remove(id);
            OnChatUpdated?.Invoke(this, id, id, change, MyLobbyStatusCode.Success);
        }

        public string GetMemberName(ulong userId) { return Network.NameOf(userId); }

        public void Leave()
        {
            IsValid = false;
            Network.ClientLeaveLobby(LobbyId);
        }

        public bool RequestData()
        {
            OnDataReceived?.Invoke(true, this, OwnerId);
            return true;
        }

        public string GetData(string key)
        {
            string value;
            return data.TryGetValue(key, out value) ? value : "";
        }

        public bool SetData(string key, string value, bool important = true)
        {
            data[key] = value ?? "";
            Network.ServerSetLobbyData(key, value ?? "");
            return true;
        }

        public bool DeleteData(string key) { return data.Remove(key); }

        public bool SendChatMessage(string text, byte channel, long targetId = 0L, ChatMessageCustomData? customData = null, List<ulong> blockedUsers = null)
        {
            OnChatReceived?.Invoke(Network.UserId, text, channel, targetId, customData, blockedUsers);
            return true;
        }

        internal void UnusedWarningSuppress()
        {
            OnKicked?.Invoke(0, false);
        }
    }

    internal sealed class LocalGameServer : IMyGameServer
    {
        public string GameDescription { get; set; } = "Space Engineers";
        public ulong ServerId => Network.UserId;
        public bool Running { get; private set; }

        public event Action PlatformConnected;
        public event Action<string> PlatformDisconnected;
        public event Action<string> PlatformConnectionFailed;
        public event Action<ulong, JoinResult, ulong, string> ValidateAuthTicketResponse;
        public event Action<ulong, ulong, bool, bool> UserGroupStatusResponse;
        public event Action<sbyte> PolicyResponse;

        public bool Start(IPEndPoint serverEndpoint, ushort steamPort, string versionString)
        {
            Running = true;
            return true;
        }

        public uint GetPublicIP() { return BitConverter.ToUInt32(IPAddress.Loopback.GetAddressBytes(), 0); }
        public void SetKeyValue(string key, string value) { }
        public void ClearAllKeyValues() { }
        public void SetGameTags(string tags) { }
        public void SetGameData(string data) { }
        public void SetModDir(string directory) { }
        public void SetDedicated(bool isDedicated) { }
        public void SetMapName(string mapName) { }
        public void SetServerName(string serverName) { }
        public void SetMaxPlayerCount(int count) { }
        public void SetBotPlayerCount(int count) { }
        public void SetPasswordProtected(bool passwdProtected) { }
        public void LogOnAnonymous() { PlatformConnected?.Invoke(); }
        public void LogOff() { Running = false; }
        public void Shutdown() { Running = false; }

        public bool BeginAuthSession(ulong userId, byte[] token, string serviceName)
        {
            // MyDedicatedServerBase.OnConnectedClient adds userId to m_pendingMembers after BeginAuthSession returns.
            Network.Enqueue(() => ValidateAuthTicketResponse?.Invoke(userId, JoinResult.OK, userId, serviceName ?? "Local"));
            return true;
        }

        public void EndAuthSession(ulong userId) { }
        public void SendUserDisconnect(ulong userId) { }
        public void EnableHeartbeats(bool enable) { }
        public void BrowserUpdateUserData(ulong userId, string playerName, int score) { }
        public bool RequestGroupStatus(ulong userId, ulong groupId) { return false; }
        public bool UserHasLicenseForApp(ulong steamId, uint appId) { return true; }
        public bool WaitStart(int timeOut) { return true; }
        public void SetServerModTemporaryDirectory() { }
        public void SetGameReady(bool state) { }

        internal void UnusedWarningSuppress()
        {
            PlatformDisconnected?.Invoke("");
            PlatformConnectionFailed?.Invoke("");
            UserGroupStatusResponse?.Invoke(0, 0, false, false);
            PolicyResponse?.Invoke(0);
        }
    }
}
