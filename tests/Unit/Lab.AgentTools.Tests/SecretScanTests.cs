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

    private (int Code, string Error) ScanStaged(string name, string content)
    {
        File.WriteAllText(Path.Combine(_repo, name), content);
        Run("git", "add", name);
        return Run("bash", "scripts/secret-scan.sh", "--staged");
    }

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
}
