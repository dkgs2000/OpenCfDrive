using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Interop;
using OpenCfDrive.Core.Models;

namespace OpenCfDrive.Tests.TestSupport;

/// <summary>Files and folders that are only online, in a test's sync root.</summary>
internal static class Placeholders
{
    /// <summary>
    /// They are created by the drive's provider, the process that connected
    /// it, as the engine does. Unconnected, Windows refuses a file inside a
    /// folder placeholder (0x801F0005), unless another test in this process
    /// happens to have a drive connected.
    /// </summary>
    public static void Create(string syncRoot, params RcloneItemMetadata[] items)
    {
        Assert.True(CfApi.Succeeded(CfApi.CfConnectSyncRoot(
            syncRoot,
            [new CF_CALLBACK_REGISTRATION { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_NONE }],
            IntPtr.Zero,
            CF_CONNECT_FLAGS.CF_CONNECT_FLAG_NONE,
            out var key)));
        try
        {
            var created = new CloudPlaceholderService().CreatePlaceholders(syncRoot, items);
            Assert.True(created.Created == items.Length, string.Join(Environment.NewLine, created.Errors));
        }
        finally
        {
            CfApi.CfDisconnectSyncRoot(key);
        }
    }
}
