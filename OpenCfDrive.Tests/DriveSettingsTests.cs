using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Configuration;
using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.Tests;

/// <summary>
/// The settings file the app writes and the service reads, and the order in
/// which a value is chosen: environment, then the file, then the default.
/// </summary>
public sealed class DriveSettingsTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "opencfdrive-settings", Guid.NewGuid().ToString("N"));

    private string SettingsPath => Path.Combine(_folder, "settings.json");

    [Fact]
    public void Load_WithoutAFile_IsEmpty()
    {
        var settings = DriveSettingsFile.Load(SettingsPath);

        Assert.Equal(new DriveSettings(), settings);
    }

    [Fact]
    public void Save_ThenLoad_RoundTrips()
    {
        var saved = new DriveSettings { SyncRoot = @"D:\Drive", Remote = "box:backup", RcUrl = "http://127.0.0.1:6000", StartAtSignIn = true };

        DriveSettingsFile.Save(saved, SettingsPath);

        Assert.Equal(saved, DriveSettingsFile.Load(SettingsPath));
        Assert.False(File.Exists(SettingsPath + ".tmp"));
    }

    /// <summary>
    /// The first drive is kept where the only one always was, the others in a
    /// list, which a file with one drive does not have. When the first goes,
    /// the next one takes its place. The other settings stay.
    /// </summary>
    [Fact]
    public void SeveralDrives_AreKept_TheFirstWhereTheOnlyOneWas()
    {
        SavedDrive photos = new(@"D:\Photos", "Photos", "photos:"), work = new(@"D:\Work", null, "work:projects"), nas = new(@"E:\Nas", "Nas", "nas:");
        var one = new DriveSettings { SyncRoot = photos.SyncRoot, DriveName = photos.DriveName, Remote = photos.Remote, Theme = AppTheme.Dark };
        Assert.Equal([photos], one.Drives);
        DriveSettingsFile.Save(one, SettingsPath);
        Assert.DoesNotContain("Drives", File.ReadAllText(SettingsPath));

        DriveSettingsFile.Save(one with { Drives = [.. one.Drives, work, nas] }, SettingsPath);
        var three = DriveSettingsFile.Load(SettingsPath);
        Assert.Equal((photos.SyncRoot, "photos:", AppTheme.Dark), (three.SyncRoot, three.Remote, three.Theme));
        Assert.Equal([photos, work, nas], three.Drives);

        var two = three with { Drives = [work, nas] };
        Assert.Equal((work.SyncRoot, work.Remote, null, AppTheme.Dark), (two.SyncRoot, two.Remote, two.DriveName, two.Theme));
        Assert.Equal([work, nas], two.Drives);
        Assert.Equal([new SavedDrive(null, null, null)], (two with { Drives = [] }).Drives);
    }

    /// <summary>
    /// Every drive runs with its own folder, name and remote and the settings
    /// they share. One set in the environment is the only one.
    /// </summary>
    [Fact]
    public void ResolveDrives_GivesEachItsOwn_AndOneForTheEnvironment()
    {
        var saved = new DriveSettings
        {
            RcloneConfig = @"C:\my.conf",
            Drives = [new SavedDrive(@"D:\Photos", "Photos", "photos:"), new SavedDrive(@"D:\Work", null, "work")],
        };

        var drives = DriveSettingsFile.ResolveDrives(saved, _ => null);
        Assert.Equal([(@"D:\Photos", "Photos", "photos:"), (@"D:\Work", "OpenCfDrive - Work", "work:")],
            drives.Select(d => (d.SyncRoot.Value, d.DisplayName, d.Remote.Value)));
        Assert.All(drives, d => Assert.Equal(@"C:\my.conf", d.RcloneConfig));

        foreach (var variable in new[] { DriveSettingsFile.SyncRootVariable, DriveSettingsFile.RemoteVariable })
        {
            string? Environment(string name) => name == variable ? "env:" : null;
            Assert.Equal([DriveSettingsFile.Resolve(saved, Environment)], DriveSettingsFile.ResolveDrives(saved, Environment));
        }
    }

    [Fact]
    public void FindDrive_TakesTheOneNamed_OrTheOnlyOne()
    {
        var two = DriveSettingsFile.ResolveDrives(
            new DriveSettings { Drives = [new SavedDrive(@"D:\Photos", null, "photos:"), new SavedDrive(@"D:\Work", null, "work:")] }, _ => null);

        Assert.Same(two[1], DriveSettingsFile.FindDrive(two, @"d:\work\"));
        Assert.Same(two[0], DriveSettingsFile.FindDrive([two[0]], null));

        foreach (var (folder, says) in new[] { (null, "There are 2 drives."), ("", "''"), (@"D:\", @"'D:\' is not the folder of a drive") })
        {
            var error = Assert.Throws<InvalidDataException>(() => DriveSettingsFile.FindDrive(two, folder));
            Assert.StartsWith(says, error.Message);
            Assert.EndsWith(@"'D:\Photos', 'D:\Work'.", error.Message);
        }
    }

    /// <summary>What belongs to a drive goes by its folder, however that is written; two drives never write to one file.</summary>
    [Fact]
    public void EachDrive_HasItsOwnFiles()
    {
        static string[] Of(string folder) =>
            [SyncStatePaths.DatabasePath(folder), SyncStatePaths.LogPath(folder), SyncStatePaths.RcloneLogPath(folder)];

        Assert.Equal(Of(@"D:\Photos"), Of(@"d:\photos\"));
        Assert.Equal(6, Of(@"D:\Photos").Concat(Of(@"D:\Work")).Distinct().Count());
    }

    /// <summary>The theme is kept by its name, which reads back, and a file from before it has none.</summary>
    [Fact]
    public void TheTheme_IsKeptByName()
    {
        foreach (var theme in Enum.GetValues<AppTheme>())
        {
            DriveSettingsFile.Save(new DriveSettings { Theme = theme }, SettingsPath);

            Assert.Contains($"\"Theme\": \"{theme}\"", File.ReadAllText(SettingsPath));
            Assert.Equal(theme, DriveSettingsFile.Load(SettingsPath).Theme);
        }

        File.WriteAllText(SettingsPath, """{ "Remote": "box:" }""");
        Assert.Null(DriveSettingsFile.Load(SettingsPath).Theme);
    }

    [Fact]
    public void Load_ABrokenFile_SaysWhichFile()
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllText(SettingsPath, "{ not json");

        var error = Assert.Throws<InvalidDataException>(() => DriveSettingsFile.Load(SettingsPath));
        Assert.Contains(SettingsPath, error.Message);
        Assert.Contains("Correct it and choose Start syncing, or delete it", error.Message); // the way out, as nothing is synced until then
    }

    [Fact]
    public void Resolve_PrefersTheEnvironment_ThenTheFile_ThenTheDefault()
    {
        var saved = new DriveSettings { SyncRoot = @"D:\FromFile", Remote = "file:" };
        var environment = new Dictionary<string, string> { [DriveSettingsFile.RemoteVariable] = "env:" };

        var effective = DriveSettingsFile.Resolve(saved, name => environment.GetValueOrDefault(name));

        Assert.Equal(new EffectiveSetting("env:", SettingSource.Environment, "OPENCFDRIVE_REMOTE"), effective.Remote);
        Assert.Equal(new EffectiveSetting(@"D:\FromFile", SettingSource.SettingsFile, "OPENCFDRIVE_ROOT"), effective.SyncRoot);
        Assert.Equal(new EffectiveSetting(DriveSettingsFile.DefaultRcUrl, SettingSource.Default, "OPENCFDRIVE_RC_URL"), effective.RcUrl);
        Assert.True(effective.HasRemote);
    }

    [Fact]
    public void ALoginForAnRcloneTheUserRuns_IsSavedEncrypted_AndReadBack()
    {
        const string password = "correct horse battery staple";
        var saved = new DriveSettings
        {
            ManageRclone = false,
            RcUrl = "http://127.0.0.1:6000",
            RcUser = "me",
            RcPasswordProtected = UserSecret.Protect(password),
        };

        DriveSettingsFile.Save(saved, SettingsPath);
        var effective = DriveSettingsFile.Resolve(DriveSettingsFile.Load(SettingsPath), _ => null);

        // Never in the file, nor in anything printed from the settings.
        Assert.DoesNotContain(password, File.ReadAllText(SettingsPath));
        Assert.Equal(("me", password), (effective.RcUser, effective.RcPassword));
        Assert.DoesNotContain(password, effective.ToString());
        Assert.Equal("Basic", effective.RcEndpoint.Authorization?.Scheme);
    }

    [Fact]
    public void ALoginInTheEnvironment_ComesWholeFromThere()
    {
        var saved = new DriveSettings { RcUser = "file-user", RcPasswordProtected = UserSecret.Protect("file-password") };
        var environment = new Dictionary<string, string>
        {
            [DriveSettingsFile.RcUserVariable] = "env-user",
            [DriveSettingsFile.RcPasswordVariable] = "env-password",
        };

        var effective = DriveSettingsFile.Resolve(saved, name => environment.GetValueOrDefault(name));

        Assert.Equal(("env-user", "env-password"), (effective.RcUser, effective.RcPassword));
    }

    [Fact]
    public void WithoutALogin_NoneIsSent()
    {
        var effective = DriveSettingsFile.Resolve(new DriveSettings { RcUrl = "http://127.0.0.1:6000" }, _ => null);

        Assert.Null(effective.RcUser);
        Assert.Null(effective.RcEndpoint.Authorization);
    }

    [Fact]
    public void AnEncryptedSecret_ThatIsNotOurs_ReadsAsNone()
    {
        Assert.Equal("s3cret", UserSecret.Unprotect(UserSecret.Protect("s3cret")));
        Assert.Null(UserSecret.Unprotect("not base64!"));
        Assert.Null(UserSecret.Unprotect(Convert.ToBase64String("plain text"u8.ToArray())));
        Assert.Null(UserSecret.Unprotect(null));
    }

    [Fact]
    public void Resolve_WithNothingSet_HasNoRemote_AndNormalisesTheDefault()
    {
        var effective = DriveSettingsFile.Resolve(new DriveSettings(), _ => null);

        Assert.False(effective.HasRemote);
        Assert.Equal("e2e:", effective.Remote.Value);
        Assert.Equal(SyncStatePaths.DefaultSyncRoot, effective.SyncRoot.Value);
    }

    [Fact]
    public void Resolve_NormalisesTheRemote()
    {
        var effective = DriveSettingsFile.Resolve(new DriveSettings { Remote = " box:backup/ " }, _ => null);

        Assert.Equal("box:backup", effective.Remote.Value);
    }

    /// <summary>
    /// The drive's name is optional: without one, or with one Windows refuses,
    /// Explorer shows the default, which names a folder other than the default one.
    /// </summary>
    [Fact]
    public void TheDriveName_IsTheOneChosen_OrTheDefault()
    {
        DriveSettingsFile.Save(new DriveSettings { DriveName = "Work" }, SettingsPath);
        Assert.Equal("Work", DriveSettingsFile.Load(SettingsPath).DriveName);
        File.WriteAllText(SettingsPath, """{ "Remote": "box:" }""");
        Assert.Null(DriveSettingsFile.Load(SettingsPath).DriveName);

        string DisplayName(string? root, string? name) =>
            DriveSettingsFile.Resolve(new DriveSettings { SyncRoot = root, DriveName = name }, _ => null).DisplayName;

        Assert.Equal("OpenCfDrive", DisplayName(null, null));
        Assert.Equal("OpenCfDrive", DisplayName(@"D:\OpenCfDrive\", "  "));
        Assert.Equal("OpenCfDrive - Photos", DisplayName(@"D:\Photos", null));
        Assert.Equal("Work", DisplayName(@"D:\Photos", "  Work "));
        Assert.Null(DriveSettingsFile.Resolve(new DriveSettings { DriveName = " " }, _ => null).DriveName);

        Assert.NotNull(SyncRootRegistrar.NameProblem("@work"));
        Assert.NotNull(SyncRootRegistrar.NameProblem(" @work"));
        Assert.Null(SyncRootRegistrar.NameProblem("work @ home"));
        Assert.Equal("OpenCfDrive - Photos", DisplayName(@"D:\Photos", "@work"));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
        }
    }
}
