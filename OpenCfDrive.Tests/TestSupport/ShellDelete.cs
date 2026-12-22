using System.Diagnostics;
using System.Text;

namespace OpenCfDrive.Tests.TestSupport;

/// <summary>
/// Deletes as Explorer does: with the shell's own file operation, for good
/// (no Recycle Bin), and from another process, since the provider's own
/// deletes raise no callbacks. Not the same as <c>rd /s</c> or
/// <see cref="Directory.Delete(string, bool)"/>: the shell deletes a folder
/// Windows has not had listed without looking into it, and leaves an empty
/// folder where one with subfolders was, saying that all went well.
/// </summary>
internal static class ShellDelete
{
    private const string Script = """
        Add-Type @"
        using System;
        using System.Runtime.InteropServices;
        public static class Shell
        {
            [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
            private struct Operation
            {
                public IntPtr Window; public uint What; public string From; public string To;
                public ushort Flags; public int Aborted; public IntPtr Names; public string Title;
            }

            [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
            private static extern int SHFileOperationW(ref Operation operation);

            public static int Delete(string path)
            {
                // FO_DELETE; FOF_SILENT | FOF_NOCONFIRMATION | FOF_NOERRORUI.
                var operation = new Operation { What = 3, From = path + "\0\0", Flags = 0x4 | 0x10 | 0x400 };
                var result = SHFileOperationW(ref operation);
                return result != 0 ? result : operation.Aborted;
            }
        }
        "@
        foreach ($path in $env:SHELL_DELETE -split '\|') { "$([Shell]::Delete($path))" }
        """;

    /// <summary>One after the other. What the shell answered to each: 0 when it says it is gone.</summary>
    public static IReadOnlyList<int> Run(params IReadOnlyCollection<string> paths)
    {
        var start = new ProcessStartInfo("powershell.exe")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes("$ProgressPreference = 'SilentlyContinue'\n" + Script)) })
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment["SHELL_DELETE"] = string.Join('|', paths);
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var text = process.StandardOutput.ReadToEndAsync();
        if (!process.WaitForExit(TimeSpan.FromSeconds(90)))
        {
            process.Kill(entireProcessTree: true);
            Assert.Fail("The shell's delete did not finish.");
        }

        Assert.True(process.ExitCode == 0, error.Result);
        return text.Result.Split((char[])['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToList();
    }
}
