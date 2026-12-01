using System.Runtime.InteropServices;

namespace OpenCfDrive.App;

/// <summary>
/// The icon Explorer shows for a kind of file, by its extension alone: the
/// file itself is not touched, since opening an online-only one would
/// download it.
/// </summary>
internal sealed class FileIcons : IDisposable
{
    private readonly Dictionary<(string Extension, int Size), Bitmap> _icons = [];

    public Bitmap For(string name, int size)
    {
        var extension = Path.GetExtension(name).ToLowerInvariant();
        if (!_icons.TryGetValue((extension, size), out var bitmap))
        {
            bitmap = Load("file" + extension, size);
            _icons[(extension, size)] = bitmap;
        }

        return bitmap;
    }

    private static Bitmap Load(string name, int size)
    {
        const uint UseFileAttributes = 0x10;
        const uint LargeIcon = 0x100;
        const uint FileAttributeNormal = 0x80;
        var bitmap = new Bitmap(size, size);
        if (SHGetFileInfo(name, FileAttributeNormal, out var info, (uint)Marshal.SizeOf<ShellFileInfo>(), LargeIcon | UseFileAttributes) == 0 ||
            info.Icon == IntPtr.Zero)
        {
            return bitmap;
        }

        try
        {
            using var icon = Icon.FromHandle(info.Icon);
            using var picture = icon.ToBitmap();
            using var g = Graphics.FromImage(bitmap);
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            g.DrawImage(picture, new Rectangle(0, 0, size, size));
        }
        finally
        {
            DestroyIcon(info.Icon);
        }

        return bitmap;
    }

    public void Dispose()
    {
        foreach (var icon in _icons.Values)
        {
            icon.Dispose();
        }

        _icons.Clear();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellFileInfo
    {
        public IntPtr Icon;
        public int Index;
        public uint Attributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string DisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string TypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SHGetFileInfo(string path, uint attributes, out ShellFileInfo info, uint size, uint flags);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr icon);
}
