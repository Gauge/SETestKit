using System.IO;
using SETestKit.Testing;

// FakeGame swaps the game's static services: tests in this assembly must not run in parallel.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace {{pascal}}.Tests
{
    public class SmokeTests
    {
        [Theory]
        [InlineData(true, true, "dedicated server")]
        [InlineData(true, false, "host")]
        [InlineData(false, false, "client")]
        public void Rules_name_the_machine_role(bool isServer, bool isDedicated, string role)
        {
            Assert.Equal(role, Rules.Role(isServer, isDedicated));
        }

        [Fact]
        public void The_session_component_loads_on_a_dedicated_server()
        {
            using var game = FakeGame.DedicatedServer();
            var session = new {{pascal}}Session();
            session.LoadData();
            Assert.True(session.Started);
            Assert.Same(session, {{pascal}}Session.Instance);
        }

        [Fact]
        public void It_loads_on_the_server_and_for_a_player()
        {
            using var net = new FakeNetwork();  // add net.Deliver() once the mod sends messages
            foreach (var machine in new[] { net.Server, net.Join() })
            {
                machine.Do(() => new {{pascal}}Session().LoadData());
                Assert.True(machine.Get(() => {{pascal}}Session.Instance.Started));
            }
        }

        [Fact]
        public void The_mod_ships_its_metadata()
        {
            Assert.True(File.Exists(ModPaths.Content("metadata.mod")));
        }
    }
}
