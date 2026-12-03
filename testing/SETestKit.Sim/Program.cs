using System;
using SETestKit.Testing;

static class Program
{
    static void Main(string[] args)
    {
        Environment.Exit(args[0] == "--changes" ? Changes.Print(args[1], args[2], args.Length > 3 ? args[3] : null) : args[0] == "--next" ? Next.Make(args[1], args[2]) : Host.Run(args));
    }
}
