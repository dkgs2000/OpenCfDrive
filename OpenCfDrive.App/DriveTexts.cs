using OpenCfDrive.Core.Control;

namespace OpenCfDrive.App;

/// <summary>How the drives are doing, in the few words that a line of a list or a tooltip has room for.</summary>
internal static class DriveTexts
{
    /// <summary>What Windows takes for the icon's tooltip.</summary>
    public const int TooltipLength = 127;

    public static DriveIndicator IndicatorOf(IDrive drive) => drive.Latest?.Indicator ?? DriveIndicator.NotSetUp;

    /// <summary>The worst first, and in the order of the settings where they are the same.</summary>
    public static IEnumerable<IDrive> WorstFirst(IEnumerable<IDrive> drives) =>
        drives.OrderBy(drive => DriveIndicators.Rank(IndicatorOf(drive)));

    /// <summary>The drive to show first: the worst of those the user should look at, or else the first.</summary>
    public static IDrive ToShow(IReadOnlyList<IDrive> drives) =>
        WorstFirst(drives).FirstOrDefault(drive => DriveIndicators.NeedsAttention(IndicatorOf(drive))) ?? drives[0];

    /// <summary>"Up to date", "Syncing: sending 2 changes", "Settings problem: ...": one line.</summary>
    public static string State(IDrive drive)
    {
        if (drive.Doing is { } doing)
        {
            return doing + "...";
        }

        if (drive.Latest is not { } latest)
        {
            return "Checking...";
        }

        if (drive.Checking)
        {
            return Checking(drive);
        }

        var (health, headline, detail) = latest.Summary;
        return health == Health.Problem ? detail.StartsWith(headline, StringComparison.CurrentCultureIgnoreCase) ? detail : $"{headline}: {detail}"
            : latest.Indicator == DriveIndicator.Syncing && detail.Length > 0 && headline == "Syncing"
                ? $"{headline}: {char.ToLowerInvariant(detail[0])}{detail[1..].TrimEnd('.')}"
            : headline;
    }

    /// <summary>"Checking the server (43%)": what a drive says while a "Sync now" is under way.</summary>
    public static string Checking(IDrive drive) => drive.Checked is { } percent ? $"Checking the server ({percent}%)" : TrayApp.CheckingText;

    /// <summary>
    /// The icon's tooltip. With one drive, its headline and, while it syncs,
    /// is offline or has files it could not sync or in conflict, what it is
    /// doing. With several, a line for each, the worst first, and how many
    /// there was no room for.
    /// </summary>
    public static string Tooltip(IReadOnlyList<IDrive> drives)
    {
        if (drives.Count == 1)
        {
            return Cut(Tooltip(drives[0]), TooltipLength);
        }

        var lines = WorstFirst(drives).Select(drive => Cut($"{Cut(drive.Name, 40)}: {drive.Latest?.Summary.Headline ?? "Checking..."}", 60)).ToList();
        for (var shown = lines.Count; ; shown--)
        {
            var text = string.Join("\n", lines.Take(shown)) + (shown < lines.Count ? $"\nand {lines.Count - shown} more" : "");
            if (text.Length <= TooltipLength)
            {
                return text;
            }
        }
    }

    private static string Tooltip(IDrive drive)
    {
        if (drive.Latest is not { } latest)
        {
            return "OpenCfDrive";
        }

        var indicator = latest.Indicator;
        var text = $"OpenCfDrive: {latest.Summary.Headline}";
        return drive.Checking ? $"{text}\n{TrayApp.CheckingText}"
            : indicator == DriveIndicator.Warning && latest.Status?.NotSynced is { Count: > 0 } ? $"{text}\nClick to see which, and what went wrong."
            : indicator == DriveIndicator.Warning && latest.Status?.Conflicts is { Count: > 0 } ? $"{text}\nClick to see which, and what to do."
            : indicator is DriveIndicator.Syncing or DriveIndicator.Offline or DriveIndicator.Warning &&
              latest.Status?.Activity?.Describe() is { Length: > 0 } doing ? $"{text}\n{doing}"
            : text;
    }

    public static string Cut(string text, int most) => text.Length <= most ? text : text[..(most - 1)] + "…";
}
