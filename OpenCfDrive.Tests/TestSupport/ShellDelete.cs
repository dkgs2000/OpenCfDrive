using System.Diagnostics;
using System.Text;

namespace OpenCfDrive.Tests.TestSupport;

/// <summary>
/// Deletes and moves as Explorer does: with the shell's own file operation, for good
/// or to the Recycle Bin (which is what the Delete key does), and from another
/// process, since the provider's own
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

            public static int Delete(string path, bool toRecycleBin)
            {
                // FO_DELETE; FOF_SILENT | FOF_NOCONFIRMATION | FOF_NOERRORUI, and FOF_ALLOWUNDO.
                var operation = new Operation { What = 3, From = path + "\0\0", Flags = (ushort)(0x4 | 0x10 | 0x400 | (toRecycleBin ? 0x40 : 0)) };
                var result = SHFileOperationW(ref operation);
                return result != 0 ? result : operation.Aborted;
            }

            public static int Move(string path, string to)
            {
                // FO_MOVE, with the same flags.
                var operation = new Operation { What = 1, From = path + "\0\0", To = to + "\0\0", Flags = (ushort)(0x4 | 0x10 | 0x400) };
                var result = SHFileOperationW(ref operation);
                return result != 0 ? result : operation.Aborted;
            }
        }
        "@
        $paths = $env:SHELL_DELETE -split '\|'
        if ($env:SHELL_MOVE_TO) {
            foreach ($path in $paths) { "$([Shell]::Move($path, $env:SHELL_MOVE_TO))" }
            exit
        }
        foreach ($path in $paths) { "$([Shell]::Delete($path, $env:SHELL_DELETE_TO -eq 'bin'))" }
        if ($env:SHELL_DELETE_TO -eq 'bin') {
            # What the test put there, and nothing else, is taken out of the bin again.
            foreach ($item in @((New-Object -ComObject Shell.Application).Namespace(10).Items())) {
                $was = Join-Path $item.ExtendedProperty('System.Recycle.DeletedFrom') $item.Name
                if ($paths -contains $was) {
                    [Console]::Error.WriteLine("in the bin: $was")
                    Remove-Item -LiteralPath $item.Path -Recurse -Force
                    Remove-Item -LiteralPath (Join-Path (Split-Path $item.Path) ((Split-Path $item.Path -Leaf) -replace '^\$R', '$I')) -Force -ErrorAction SilentlyContinue
                }
            }
        }
        """;

    /// <summary>One after the other, for good. What the shell answered to each: 0 when it says it is gone.</summary>
    public static IReadOnlyList<int> Run(params IReadOnlyCollection<string> paths) => Run(paths, toRecycleBin: false);

    /// <param name="paths">In the drive of a test.</param>
    /// <param name="toRecycleBin">As the Delete key does. The bin is left without them.</param>
    public static IReadOnlyList<int> Run(IReadOnlyCollection<string> paths, bool toRecycleBin) => Run(paths, toRecycleBin, moveTo: null);

    /// <summary>Into another folder, as by cut and paste, over what has the name there.</summary>
    public static IReadOnlyList<int> Move(IReadOnlyCollection<string> paths, string to) => Run(paths, toRecycleBin: false, to);

    private static IReadOnlyList<int> Run(IReadOnlyCollection<string> paths, bool toRecycleBin, string? moveTo)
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
        start.Environment["SHELL_DELETE_TO"] = toRecycleBin ? "bin" : string.Empty;
        start.Environment["SHELL_MOVE_TO"] = moveTo ?? string.Empty;
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var text = process.StandardOutput.ReadToEndAsync();
        if (!process.WaitForExit(TimeSpan.FromSeconds(90)))
        {
            process.Kill(entireProcessTree: true);
            Assert.Fail("The shell did not finish.");
        }

        Assert.True(process.ExitCode == 0, error.Result);
        return text.Result.Split((char[])['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToList();
    }
}
