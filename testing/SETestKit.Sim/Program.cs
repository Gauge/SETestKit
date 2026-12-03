using System;

static class Program
{
    static void Main(string[] args)
    {
        Environment.Exit(SETestKit.Testing.Host.Run(args[0], args[1]));
    }
}
