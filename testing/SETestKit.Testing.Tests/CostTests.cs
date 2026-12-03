using System;
using System.Threading;
using SETestKit.Testing;

namespace SETestKit.Tests
{
    public class CostTests
    {
        static int sink;
        static void Work(int times) { for (int i = 0; i < times; i++) sink += i % 7; }

        [Fact]
        public void The_same_work_costs_the_same_and_more_costs_more()
        {
            double a = Cost.Of(() => Work(10000)), b = Cost.Of(() => Work(10000)), more = Cost.Of(() => Work(11000));
            Assert.InRange(b / a, 0.99, 1.01);
            Assert.InRange(more / a, 1.08, 1.12);
            double other = 0;
            var thread = new Thread(() => other = Cost.Of(() => Work(10000)));
            thread.Start();
            thread.Join();
            Assert.InRange(other / a, 0.99, 1.01);
        }
    }
}
