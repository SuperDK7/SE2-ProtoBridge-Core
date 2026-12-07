namespace SE2ProtoBridgeCore.Tests;

using System;
using System.Reflection;
using System.Threading.Tasks;

internal static class Program
{
    public static Task<int> Main(string[] args)
    {
        string? filter = null;
        for (var i = 0; i < args.Length; i++)
        {
            if ((string.Equals(args[i], "--filter", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(args[i], "-f", StringComparison.OrdinalIgnoreCase)) &&
                i + 1 < args.Length)
            {
                filter = args[++i];
            }
            else if (args[i].StartsWith("--filter=", StringComparison.OrdinalIgnoreCase))
            {
                filter = args[i]["--filter=".Length..];
            }
        }

        return TestRunner.RunAsync(Assembly.GetExecutingAssembly(), filter);
    }
}
