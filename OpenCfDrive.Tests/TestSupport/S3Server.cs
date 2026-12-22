using System.Diagnostics;
using System.Text;

namespace OpenCfDrive.Tests.TestSupport;

/// <summary>
/// An S3 server of its own (<c>rclone serve s3</c> over a temp folder), set up
/// as a remote of an rclone daemon: a server that keeps content hashes.
/// </summary>
internal sealed class S3Server : IDisposable
{
    private readonly Process _process;

    private S3Server(Process process, string folder)
    {
        _process = process;
        Folder = folder;
    }

    /// <summary>Where the bucket's files are on disk.</summary>
    public string Folder { get; }

    /// <summary>The remote's path, as the engine takes it.</summary>
    public string Remote => "s3test:bucket";

    public static async Task<S3Server> StartAsync(string tempRoot, string rcUrl)
    {
        var data = Path.Combine(tempRoot, "s3");
        var bucket = Path.Combine(data, "bucket");
        Directory.CreateDirectory(bucket);
        var port = RcloneTestEnvironment.GetFreePort();
        var info = new ProcessStartInfo(Prerequisites.RcloneExe)
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardError = true,
        };
        foreach (var argument in new[]
        {
            "serve", "s3", data, "--addr", $"127.0.0.1:{port}", "--auth-key", "testkey,testsecret",
            "--config", Path.Combine(tempRoot, "s3.conf"), "--dir-cache-time", "0s",
        })
        {
            info.ArgumentList.Add(argument);
        }

        var process = Process.Start(info)!;
        var server = new S3Server(process, bucket);

        // It says where it serves once it does.
        var serving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null)
            {
                serving.TrySetException(new InvalidOperationException("rclone serve s3 ended."));
            }
            else if (e.Data.Contains($"127.0.0.1:{port}", StringComparison.Ordinal))
            {
                serving.TrySetResult();
            }
        };
        process.BeginErrorReadLine();
        await serving.Task.WaitAsync(TimeSpan.FromSeconds(30));

        using var client = new HttpClient();
        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            name = "s3test",
            type = "s3",
            parameters = new
            {
                provider = "Rclone",
                access_key_id = "testkey",
                secret_access_key = "testsecret",
                endpoint = $"http://127.0.0.1:{port}",
                use_multipart_uploads = "false",
            },
        });
        using var response = await client.PostAsync($"{rcUrl}/config/create", new StringContent(json, Encoding.UTF8, "application/json"));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return server;
    }

    public void Dispose()
    {
        if (!_process.HasExited)
        {
            _process.Kill();
            _process.WaitForExit(5000);
        }

        _process.Dispose();
    }
}
