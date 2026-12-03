using System;
using System.Collections.Generic;
using System.Text;
using Sandbox.ModAPI;
using SETestKit.Testing;
using VRage.Game.ModAPI;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace SETestKit.Tests
{
    public enum Band { Short, Long }

    /// <summary>A mod that keeps its state in statics, as most do.</summary>
    public class Radio
    {
        public static readonly List<string> Heard = new();
        public static bool Echo;
        public int Volume;
        public Band Band;

        public static void Load() => MyAPIGateway.Multiplayer.RegisterSecureMessageHandler(7, Hear);

        static void Hear(ushort channel, byte[] data, ulong sender, bool fromServer)
        {
            Heard.Add($"{Encoding.UTF8.GetString(data)} from {sender}{(fromServer ? " (server)" : "")}");
            if (Echo) MyAPIGateway.Multiplayer.SendMessageToServer(7, data);
        }

        public static byte[] Say(string text) => Encoding.UTF8.GetBytes(text);
        public static string All => string.Join(", ", Heard);
    }

    public sealed class FakeNetworkTests : IDisposable
    {
        readonly FakeNetwork net = new();
        readonly FakeMachine ann, ben;

        public FakeNetworkTests()
        {
            ann = net.Join();
            ben = net.Join();
            foreach (var machine in new[] { net.Server, ann, ben }) machine.Do(Radio.Load);
        }

        public void Dispose() => net.Dispose();

        string Heard(FakeMachine machine) => machine.Get(() => Radio.All);

        [Fact]
        public void A_player_reaches_the_server_and_statics_are_separate()
        {
            ann.Do(() => MyAPIGateway.Multiplayer.SendMessageToServer(7, Radio.Say("hi")));
            Assert.Equal("", Heard(net.Server));  // nothing arrives before Deliver
            Assert.Equal(1, net.Deliver());
            Assert.Equal("hi from 2", Heard(net.Server));
            Assert.Equal("", Heard(ann));
            Assert.Empty(Radio.Heard);
            Assert.Null(MyAPIGateway.Multiplayer);
        }

        [Fact]
        public void A_players_broadcast_looks_like_the_servers_to_other_players()
        {
            ann.Do(() => MyAPIGateway.Multiplayer.SendMessageToOthers(7, Radio.Say("hi")));
            net.Deliver();
            Assert.Equal("hi from 2", Heard(net.Server));
            Assert.Equal("hi from 1 (server)", Heard(ben));
            Assert.Equal("", Heard(ann));
        }

        [Fact]
        public void A_player_cannot_message_another_player_directly()
        {
            ann.Do(() => MyAPIGateway.Multiplayer.SendMessageTo(7, Radio.Say("psst"), 3));
            ann.Do(() => MyAPIGateway.Multiplayer.SendMessageTo(7, Radio.Say("server"), 1));
            Assert.Equal(1, net.Deliver());
            Assert.Equal("", Heard(ben));
            Assert.Equal("server from 2", Heard(net.Server));
        }

        [Fact]
        public void The_server_reaches_all_players_or_one()
        {
            net.Server.Do(() => MyAPIGateway.Multiplayer.SendMessageToOthers(7, Radio.Say("all")));
            net.Server.Do(() => MyAPIGateway.Multiplayer.SendMessageTo(7, Radio.Say("ben"), 3));
            net.Deliver();
            Assert.Equal("all from 1 (server)", Heard(ann));
            Assert.Equal("all from 1 (server), ben from 1 (server)", Heard(ben));
            Assert.Equal("", Heard(net.Server));
        }

        [Theory]
        [InlineData(true, "me from 0 (server)")]
        [InlineData(false, "me from 1 (server)")]
        public void A_server_hears_itself_at_once(bool dedicated, string heard)
        {
            using var other = new FakeNetwork(dedicated);
            other.Server.Do(Radio.Load);
            other.Server.Do(() => MyAPIGateway.Multiplayer.SendMessageToServer(7, Radio.Say("me")));
            Assert.Equal(heard, Heard(other.Server));
        }

        [Fact]
        public void Large_unreliable_messages_are_refused_and_small_ones_can_be_lost()
        {
            Assert.False(ann.Get(() => MyAPIGateway.Multiplayer.SendMessageToServer(7, new byte[1025], false)));
            net.LoseUnreliable = true;
            Assert.True(ann.Get(() => MyAPIGateway.Multiplayer.SendMessageToServer(7, Radio.Say("lost"), false)));
            ann.Do(() => MyAPIGateway.Multiplayer.SendMessageToServer(7, Radio.Say("kept")));
            net.Deliver();
            Assert.Equal("kept from 2", Heard(net.Server));
        }

        [Fact]
        public void Late_players_miss_what_came_before_and_leavers_are_dropped()
        {
            net.Server.Do(() => MyAPIGateway.Multiplayer.SendMessageToOthers(7, Radio.Say("early")));
            var late = net.Join();
            late.Do(Radio.Load);
            ann.Do(() => MyAPIGateway.Multiplayer.SendMessageToServer(7, Radio.Say("bye")));
            net.Leave(ann);
            net.Deliver();
            Assert.Equal("", Heard(late));
            Assert.Equal("", Heard(net.Server));
            Assert.Equal("early from 1 (server)", Heard(ben));
        }

        [Fact]
        public void Machines_answering_each_other_forever_are_reported()
        {
            net.Server.Do(() => MyAPIGateway.Multiplayer.RegisterSecureMessageHandler(7, (c, data, sender, s) => MyAPIGateway.Multiplayer.SendMessageTo(7, data, sender)));
            ann.Do(() => Radio.Echo = true);
            ann.Do(() => MyAPIGateway.Multiplayer.SendMessageToServer(7, Radio.Say("loop")));
            Assert.Contains("forever", Assert.Throws<InvalidOperationException>(() => net.Deliver(50)).Message);
        }

        [Fact]
        public void Each_machine_keeps_its_own_objects_in_the_same_variable()
        {
            Radio radio = null;
            int read = 0, set = 5;
            Band band = Band.Short;
            ann.Do(() => band = new Radio { Band = Band.Long }.Band);
            Assert.Equal(Band.Long, band);
            ann.Do(() => radio = new Radio { Volume = set });
            ben.Do(() => radio = new Radio { Volume = set + 1 });
            ann.Do(() => read = radio.Volume);
            Assert.Equal(5, read);
            Assert.Equal(6, ben.Get(() => radio.Volume));
            Assert.Null(radio);
            radio = new Radio();
            Assert.Contains("made outside this machine", Assert.Throws<InvalidOperationException>(() => ann.Do(() => radio.Volume++)).Message);
            Assert.Contains("cannot leave", Assert.Throws<InvalidOperationException>(() => ann.Get(() => new Radio[1])).Message);
        }

        [Fact]
        public void Everyone_sees_the_players_online()
        {
            int Online(FakeMachine machine) => machine.Get(() =>
            {
                var found = new List<IMyPlayer>();
                MyAPIGateway.Players.GetPlayers(found);
                return found.Count;
            });
            Assert.Equal(2, Online(net.Server));
            Assert.Equal(2, Online(ben));
            net.Leave(ann);
            Assert.Equal(1, Online(net.Server));
            Assert.Equal(3UL, ben.Get(() => MyAPIGateway.Session.Player.SteamUserId));
        }
    }
}
