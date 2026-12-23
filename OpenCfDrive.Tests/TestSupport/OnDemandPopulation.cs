using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Interop;

namespace OpenCfDrive.Tests.TestSupport;

/// <summary>For tests that need Windows to ask for a folder's contents.</summary>
internal static class OnDemandPopulation
{
    /// <summary>
    /// Has Windows ask for the folder's contents when it is next opened, as
    /// versions up to 0.7.4 did for folders that held nothing local. The drive
    /// no longer does this to a folder that is a placeholder already.
    /// </summary>
    public static bool EnableOnDemandPopulation(this CloudPlaceholderService _, string directoryPath) =>
        CfApi.Succeeded(CloudPlaceholderService.WithWin32Handle(directoryPath, handle => CfApi.CfUpdatePlaceholder(
            handle,
            IntPtr.Zero,
            IntPtr.Zero,
            0,
            IntPtr.Zero,
            0,
            CF_UPDATE_FLAGS.CF_UPDATE_FLAG_ENABLE_ON_DEMAND_POPULATION,
            out long _,
            IntPtr.Zero)));
}
