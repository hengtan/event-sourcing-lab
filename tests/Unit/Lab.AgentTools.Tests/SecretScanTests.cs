using System.Diagnostics;

namespace Lab.AgentTools.Tests;

public class SecretScanTests : IDisposable
{
    private readonly string _repo = Path.Combine(Path.GetTempPath(), $"scan-{Guid.NewGuid():N}");

    public SecretScanTests()
    {
        Directory.CreateDirectory(Path.Combine(_repo, "scripts"));
        File.Copy(Path.Combine(Root(), "scripts", "secret-scan.sh"), Path.Combine(_repo, "scripts", "secret-scan.sh"));
        Run("git", "init", "-q");
    }

    public void Dispose()
    {
        Directory.Delete(_repo, recursive: true);
        GC.SuppressFinalize(this);
    }

    private static string Root()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "EventSourcingLab.sln")))
        {
            dir = Path.GetDirectoryName(dir);
        }

        return dir ?? throw new InvalidOperationException("The repository root was not found.");
    }

    private (int Code, string Error) Run(string file, params string[] args)
    {
        var info = new ProcessStartInfo(file) { WorkingDirectory = _repo, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var arg in args)
        {
            info.ArgumentList.Add(arg);
        }

        using var process = Process.Start(info)!;
        var error = process.StandardError.ReadToEnd();
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, error);
    }

    private (int Code, string Error) ScanStaged(string name, string content) => Scan("--staged", name, content);

    private (int Code, string Error) Scan(string mode, string name, string content) => Scan(mode, name, System.Text.Encoding.UTF8.GetBytes(content));

    private (int Code, string Error) Scan(string mode, string name, byte[] content)
    {
        var path = Path.Combine(_repo, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
        Run("git", "add", name);
        return Run("bash", "scripts/secret-scan.sh", mode);
    }

    private static string AccessKey() => "AKIA" + "ABCDEFGHIJKLMNOP";

    [Theory]
    [InlineData("sk_live_", "abcdefghijklmnopqrstuvwx")]
    [InlineData("AKIA", "ABCDEFGHIJKLMNOP")]
    [InlineData("ghp_", "abcdefghijklmnopqrstuvwxyzABCDEFGHIJ")]
    public void A_known_secret_shape_stops_the_commit(string prefix, string body)
    {
        var (code, error) = ScanStaged("config.txt", $"value = {prefix}{body}\n");

        code.ShouldBe(1);
        error.ShouldContain("config.txt:1");
    }

    [Fact]
    public void A_long_quoted_credential_assignment_stops_the_commit()
    {
        var (code, _) = ScanStaged("settings.json", "{ \"apiKey\": \"" + new string('Q', 40) + "\" }\n");

        code.ShouldBe(1);
    }

    [Fact]
    public void A_private_key_block_stops_the_commit()
    {
        var (code, _) = ScanStaged("id.pem", "-----BEGIN " + "PRIVATE KEY-----\nabc\n");

        code.ShouldBe(1);
    }

    [Fact]
    public void Ordinary_code_and_short_development_values_pass()
    {
        var (code, _) = ScanStaged("ok.cs", "var password = \"lab\";\nvar key = Environment.GetEnvironmentVariable(\"AUTH_SIGNING_KEY\");\n");

        code.ShouldBe(0);
    }

    [Theory]
    [InlineData("--staged")]
    [InlineData("--all")]
    public void Both_modes_refuse_a_secret_and_name_the_file_and_the_line(string mode)
    {
        var (code, error) = Scan(mode, "deploy/settings.env", $"REGION=eu\nKEY={AccessKey()}\n");

        code.ShouldBe(1);
        error.ShouldContain("deploy/settings.env:2");
    }

    /// <summary>
    /// The commit takes what is in the index, so a file staged and then removed from disk still lands in it and has to be read from there.
    /// </summary>
    [Fact]
    public void A_file_staged_and_then_deleted_from_disk_is_read_from_the_index()
    {
        File.WriteAllText(Path.Combine(_repo, "gone.txt"), $"KEY={AccessKey()}\n");
        Run("git", "add", "gone.txt");
        File.Delete(Path.Combine(_repo, "gone.txt"));

        var (code, error) = Run("bash", "scripts/secret-scan.sh", "--staged");

        code.ShouldBe(1);
        error.ShouldContain("gone.txt:1");
    }

    [Theory]
    [InlineData("--staged")]
    [InlineData("--all")]
    public void Both_modes_pass_a_repository_without_secrets(string mode)
    {
        var (code, _) = Scan(mode, "notes.md", "Keys come from the environment.\n");

        code.ShouldBe(0);
    }

    /// <summary>
    /// The scan reads only the first hit of a file. With thousands of hits the reader closes the pipe while grep is still writing,
    /// and under pipefail that broken pipe once made the whole file count as clean.
    /// </summary>
    [Theory]
    [InlineData("--staged")]
    [InlineData("--all")]
    public void A_file_with_thousands_of_hits_is_refused_like_a_file_with_one(string mode)
    {
        var dump = string.Concat(Enumerable.Range(1, 20_000).Select(i => $"key {i} = {AccessKey()}\n"));

        var (code, error) = Scan(mode, "dump.txt", dump);

        code.ShouldBe(1);
        error.ShouldContain("dump.txt:1");
    }

    [Theory]
    [InlineData("--staged")]
    [InlineData("--all")]
    public void Content_that_is_not_valid_text_is_scanned_all_the_same(string mode)
    {
        byte[] blob = [0x00, 0x01, 0xff, 0xfe, 0x20, .. System.Text.Encoding.ASCII.GetBytes(AccessKey()), 0x20, 0xff, 0x0a];

        var (code, error) = Scan(mode, "blob.dat", blob);

        code.ShouldBe(1);
        error.ShouldContain("blob.dat:");
    }

    [Theory]
    [InlineData("node_modules/pkg/index.js")]
    [InlineData("web/package-lock.json")]
    [InlineData("assets/logo.png")]
    public void A_path_on_the_skip_list_is_not_read_while_the_same_value_elsewhere_is_refused(string skipped)
    {
        var (skippedCode, _) = Scan("--all", skipped, $"{AccessKey()}\n");
        var (code, error) = Scan("--all", "src/config.js", $"{AccessKey()}\n");

        skippedCode.ShouldBe(0);
        code.ShouldBe(1);
        error.ShouldContain("src/config.js:1");
        error.ShouldNotContain(skipped);
    }
}
