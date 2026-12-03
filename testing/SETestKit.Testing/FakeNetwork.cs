using System;
using System.Collections.Generic;
using System.Linq;
using VRage.Game.ModAPI;

namespace SETestKit.Testing
{
    /// <summary>
    /// A server and its players in one test, each running its own copy of the mod's code, so statics are
    /// separate as they are on separate computers. Messages travel by the game's own rules (below).
    ///
    /// <code>
    /// using var net = new FakeNetwork();
    /// var player = net.Join();
    /// net.Server.Do(() => new MySession().LoadData());
    /// player.Do(() => new MySession().LoadData());
    /// player.Do(() => MySession.Instance.AskForHelp());
    /// net.Deliver();
    /// Assert.Equal(1, net.Server.Get(() => MySession.Instance.Requests));
    /// </code>
    ///
    /// The rules, from the game's code (MyModAPIHelper.MyMultiplayer, MyReplicationServer):
    ///   A player's SendMessageTo another player never arrives: the server sends it back to whoever sent it.
    ///   A player's SendMessageToOthers reaches the server as that player, and the other players as if the
    ///   SERVER had sent it (sender = the server, fromServer = true).
    ///   A server messaging itself runs the handler at once, inside the call; on a dedicated server the sender is 0.
    ///   Unreliable messages over 1024 bytes are refused (the call returns false).
    ///
    /// What it does not fake: the game's own syncing of blocks and grids. Entities exist only where a test puts them.
    /// </summary>
    public sealed class FakeNetwork : IDisposable
    {
        readonly record struct Packet(FakeMachine From, FakeMachine To, SentMessage Message);

        readonly Queue<Packet> wire = new();
        readonly List<FakeMachine> players = new();
        ulong lastId = 1;

        public FakeMachine Server { get; }
        /// <summary>The players joined to the server, not counting a hosting one.</summary>
        public IReadOnlyList<FakeMachine> Players => players;
        /// <summary>When set, unreliable messages are lost on the way.</summary>
        public bool LoseUnreliable;

        /// <param name="dedicated">false: the server is a player hosting the game</param>
        public FakeNetwork(bool dedicated = true)
        {
            Server = new FakeMachine(this, () => dedicated ? FakeGame.DedicatedServer(1) : FakeGame.Server(1));
        }

        /// <summary>A player joins. Messages sent before this do not reach them.</summary>
        public FakeMachine Join()
        {
            ulong id = ++lastId;
            var player = new FakeMachine(this, () => FakeGame.Client(id, Server.Id));
            players.Add(player);
            return player;
        }

        /// <summary>A player leaves. What they sent and has not arrived is dropped, as the server does.</summary>
        public void Leave(FakeMachine player) => players.Remove(player);

        /// <summary>Carries messages, and runs InvokeOnGameThread work, until nothing is left. Returns how many arrived.</summary>
        public int Deliver(int limit = 10000)
        {
            int carried = 0, arrived = 0;
            do
            {
                while (wire.Count > 0)
                {
                    if (++carried > limit)
                        throw new InvalidOperationException($"still sending after {limit} messages: machines are answering each other forever (channel {wire.Peek().Message.Channel})");
                    if (Arrive(wire.Dequeue()))
                        arrived++;
                }
                foreach (var machine in Machines) machine.Inside(machine.Game.Pump);
            }
            while (wire.Count > 0);
            return arrived;
        }

        public void Dispose() { wire.Clear(); players.Clear(); }

        IEnumerable<FakeMachine> Machines => players.Prepend(Server).ToArray();

        internal IEnumerable<IMyPlayer> Online => Machines.Where(m => m.Player != null).Select(m => m.Player.Object);

        internal void Send(FakeMachine from, SentMessage message)
        {
            if (from != Server)
                Post(from, Server, message);
            else if (message.Via == "others")
                players.ForEach(p => Post(Server, p, message));
            else if (message.Via == "server" || message.To == Server.Id)
                Server.Receive(message, Server.Game.IsDedicated ? 0 : Server.Id, true);
            else if (players.Find(p => p.Id == message.To) is { } player)
                Post(Server, player, message);
        }

        void Post(FakeMachine from, FakeMachine to, SentMessage message)
        {
            if (!LoseUnreliable || message.Reliable)
                wire.Enqueue(new Packet(from, to, message with { Data = (byte[])message.Data.Clone() }));
        }

        bool Arrive(Packet packet)
        {
            var (from, to, message) = packet;
            bool meant = message.Via != "to" || message.To == to.Id;
            if (to != Server)
            {
                meant &= players.Contains(to);
                if (meant)
                    to.Receive(message, Server.Id, true);
                return meant;
            }
            if (!players.Contains(from))
                return false;
            if (meant)
                Server.Receive(message, from.Id, false);
            if (message.Via == "others")
                players.Where(p => p != from).ToList().ForEach(p => Post(Server, p, message));
            else if (message.Via == "to")
                Post(Server, from, message);
            return meant;
        }
    }
}
