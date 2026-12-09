using System.Runtime.InteropServices;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Interop;

namespace OpenCfDrive.Tests.TestSupport;

/// <summary>
/// Makes items Windows cannot read ("The cloud file metadata is corrupt and
/// unreadable"), as it writes them when given several in one call: once one
/// has a long identity (133 bytes or more for a file, 148 for a folder),
/// every later one with a shorter identity comes out so, while the call
/// reports success. Must run in the process connected to the sync root.
/// </summary>
internal static class CorruptPlaceholders
{
    public const string NotOnThisWindows = "This Windows writes no unreadable placeholders when given several in one call.";

    /// <summary>An identity long enough to break the items after it in the same call.</summary>
    public static string LongIdentity(string tail) => new string('x', 200 - tail.Length) + tail;

    /// <summary>
    /// Creates <paramref name="items"/> in <paramref name="folder"/> in one
    /// CfCreatePlaceholders call, as versions before one per call did; the
    /// paths that came out unreadable.
    /// </summary>
    public static IReadOnlyList<string> CreateInOneCall(string folder, IReadOnlyList<PlaceholderEntry> items)
    {
        var pointers = new List<IntPtr>();
        try
        {
            var infos = items.Select(entry =>
            {
                var identity = CloudPlaceholderService.BuildFileIdentity(entry.FileIdentity);
                var pointer = Marshal.AllocHGlobal(identity.Length);
                pointers.Add(pointer);
                Marshal.Copy(identity, 0, pointer, identity.Length);
                return CloudPlaceholderService.BuildCreateInfo(entry, pointer, (uint)identity.Length);
            }).ToArray();
            var hr = CfApi.CfCreatePlaceholders(folder, infos, (uint)infos.Length, CF_CREATE_FLAGS.CF_CREATE_FLAG_NONE, out _);
            if (!CfApi.Succeeded(hr))
            {
                throw new InvalidOperationException($"CfCreatePlaceholders failed in '{folder}': 0x{hr:X8}");
            }
        }
        finally
        {
            pointers.ForEach(Marshal.FreeHGlobal);
        }

        return items
            .Select(item => Path.Combine(folder, item.RelativeName))
            .Where(CloudPlaceholderService.IsCorrupt)
            .ToList();
    }

    /// <summary>
    /// An unreadable folder or online-only file named <paramref name="name"/>
    /// in <paramref name="folder"/>, after a folder <paramref name="opener"/>
    /// with a long identity made in the same call (it comes out readable).
    /// False if this Windows wrote it readable.
    /// </summary>
    public static bool Make(string folder, string name, bool isDirectory, string? opener = null, string? identity = null)
    {
        var now = DateTimeOffset.UtcNow;
        opener ??= name + "-opener";
        var broken = CreateInOneCall(folder,
        [
            new PlaceholderEntry(opener, true, 0, now, LongIdentity(opener + "/")),
            new PlaceholderEntry(name, isDirectory, isDirectory ? 0 : 5, now, identity ?? name + (isDirectory ? "/" : "")),
        ]);
        return broken.Contains(Path.Combine(folder, name));
    }

    /// <summary>Removes every unreadable item under <paramref name="folder"/> (a test's leftovers).</summary>
    public static void RemoveAll(string folder)
    {
        if (!Directory.Exists(folder))
        {
            return;
        }

        foreach (var entry in Directory.EnumerateFileSystemEntries(folder))
        {
            if (CloudPlaceholderService.RemoveCorrupt(entry) == CorruptRemoval.NotCorrupt && Directory.Exists(entry))
            {
                RemoveAll(entry);
            }
        }
    }
}
