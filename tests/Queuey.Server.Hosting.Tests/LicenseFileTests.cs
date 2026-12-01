using Queuey.Server.Hosting;

namespace Queuey.Server.Hosting.Tests;

/// <summary>
/// <see cref="LicenseFile"/>: what is taken as a license file, and that the file waiting for the server's judgement never stays
/// behind — not when the server refuses it, not when the wait is cancelled, not when something throws.
/// </summary>
[Collection(nameof(DockerSeam))]
public sealed class LicenseFileTests : IDisposable
{
    private const string Token = "eyJhbGciOiJFUzI1NiJ9.eyJzdWIiOiJsaWMtNDIifQ.c2lnbmF0dXJl";

    private const string Accepted = """
        {"edition":"custom","plan":"Team","state":"licensed","licenseId":"lic-42","customer":"Acme","environment":"production",
         "expiresAt":"2027-12-01T00:00:00+00:00","volumeWindowDays":30,"version":"1.0.0"}
        """;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "queuey-license-file-tests", Guid.NewGuid().ToString("N"));
    private readonly ServerFolder _folder;
    private Func<DockerCall, CancellationToken, Task<DockerResult>> _license = (_, _) => Task.FromResult(new DockerResult(0, Accepted, ""));
    private readonly List<string> _calls = new();

    public LicenseFileTests()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "license"));
        File.WriteAllText(Path.Combine(_dir, "compose.yaml"), "name: queuey");
        _folder = new ServerFolder(_dir);
        ServerDocker.Runner = (call, ct) =>
        {
            _calls.Add(string.Join(" ", call.Args));
            return call.Args[1] == "ps"
                ? Task.FromResult(new DockerResult(0, """{"Service":"server","State":"running","Health":"healthy","ExitCode":0}""", ""))
                : _license(call, ct);
        };
    }

    public void Dispose()
    {
        ServerDocker.Runner = (_, _) => throw new InvalidOperationException("No docker outside a test.");
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private string Target => Path.Combine(_dir, "license", "queuey.license");
    private string Candidate => Path.Combine(_dir, "license", "queuey.license.candidate");

    [Theory]
    [InlineData(Token, Token)]
    [InlineData("\r\n  " + Token + "\r\n\r\n", Token)]
    [InlineData("a-_9.B.c", "a-_9.B.c")]
    [InlineData("", null)]
    [InlineData("a.b", null)]
    [InlineData("a.b.c.d", null)]
    [InlineData("a..c", null)]
    [InlineData("a.b=.c", null)]
    [InlineData("a.b+/.c", null)]
    [InlineData("a.b c.d", null)]
    [InlineData("{\"license\":\"x\"}", null)]
    public void A_license_file_is_one_compact_jws_with_the_blanks_around_it_trimmed(string text, string? license)
        => Assert.Equal(license, LicenseFile.AsCompactJws(text));

    [Fact]
    public async Task The_server_judges_the_candidate_by_its_path_in_the_container_and_an_accepted_one_replaces_the_file()
    {
        File.WriteAllText(Target, "old");
        string? judged = null;
        _license = (call, _) =>
        {
            judged = File.ReadAllText(Candidate);
            Assert.Equal("old", File.ReadAllText(Target));
            return Task.FromResult(new DockerResult(0, Accepted, ""));
        };

        LicenseInstallResult result = await LicenseFile.InstallAsync(_folder, Token, CancellationToken.None);

        Assert.Equal(LicenseInstallOutcome.Installed, result.Outcome);
        Assert.Equal(Token, judged);
        Assert.Equal(Token, File.ReadAllText(Target));
        Assert.False(File.Exists(Candidate));
        Assert.Contains("compose exec -T -e License__Path=/etc/queuey/license/queuey.license.candidate server dotnet Queuey.Server.dll license --format json", _calls);
    }

    [Fact]
    public async Task A_cancelled_judgement_leaves_the_license_file_and_no_candidate()
    {
        File.WriteAllText(Target, "old");
        using var cancel = new CancellationTokenSource();
        _license = async (_, ct) =>
        {
            Assert.True(File.Exists(Candidate));
            cancel.Cancel();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("not reached");
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => LicenseFile.InstallAsync(_folder, Token, cancel.Token));

        Assert.Equal("old", File.ReadAllText(Target));
        Assert.False(File.Exists(Candidate));
    }

    [Fact]
    public async Task A_failure_while_installing_leaves_no_candidate()
    {
        // Lisensfilen er en mappe, så flyttingen kaster etter at serveren har godtatt kandidaten.
        Directory.CreateDirectory(Target);

        await Assert.ThrowsAnyAsync<IOException>(() => LicenseFile.InstallAsync(_folder, Token, CancellationToken.None));

        Assert.False(File.Exists(Candidate));
    }

    [Fact]
    public async Task A_candidate_left_by_an_earlier_run_does_not_stop_a_new_one()
    {
        File.WriteAllText(Candidate, "left behind");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(Candidate, UnixFileMode.UserRead);

        LicenseInstallResult result = await LicenseFile.InstallAsync(_folder, Token, CancellationToken.None);

        Assert.Equal(LicenseInstallOutcome.Installed, result.Outcome);
        Assert.Equal(Token, File.ReadAllText(Target));
        Assert.False(File.Exists(Candidate));
    }
}
