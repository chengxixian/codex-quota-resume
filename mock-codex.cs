using System;
using System.IO;
using System.Text;
using System.Threading;

// Test double for codex.exe. It records every argument and the working directory,
// emits stdout/stderr, then exits with MOCK_CODEX_EXIT (default 0).
internal static class MockCodex
{
    private static int Main(string[] args)
    {
        string dir = AppDomain.CurrentDomain.BaseDirectory;
        StringBuilder sb = new StringBuilder();
        sb.AppendLine("BEGIN " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"));
        sb.AppendLine("CWD=" + Directory.GetCurrentDirectory());
        sb.AppendLine("ARGC=" + args.Length);
        for (int i = 0; i < args.Length; i++) sb.AppendLine("ARG[" + i + "]=" + args[i]);
        sb.AppendLine("END");
        File.AppendAllText(Path.Combine(dir, "mock-call.txt"), sb.ToString(), new UTF8Encoding(false));
        Console.WriteLine("mock-codex started; argc=" + args.Length);
        Console.Error.WriteLine("mock-codex stderr sample");
        Thread.Sleep(350);
        int code = 0;
        int.TryParse(Environment.GetEnvironmentVariable("MOCK_CODEX_EXIT") ?? "0", out code);
        return code;
    }
}
