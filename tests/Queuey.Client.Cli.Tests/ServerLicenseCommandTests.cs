using System.Text.Json;
using Queuey.Client.Cli;
using Queuey.Server.Hosting;

namespace Queuey.Client.Cli.Tests;

/// <summary>
/// <c>queuey server license</c>, which shows the license, and <c>queuey server license install</c> (selfhost 1.8) against the
/// same Docker as the other server verbs. What is under test
/// is that the running server judges the file before the license in force is touched, that only a license it accepts
/// replaces it, that the file waiting for the judgement never stays behind, and that the license's content is never printed.
/// </summary>
public sealed partial class ServerCommandTests
{
    // Tre deler med base64url, som en lisens fra konsollet. Delene er lette å kjenne igjen hvis de havner i utdata.
    private const string Header = "eyJhbGciOiJFUzI1NiIsImtpZCI6ImsxIn0";
    private const string Body = "eyJzdWIiOiJsaWMtNDIiLCJjdXN0b21lciI6IkFjbWUifQ";
    private const string Signature = "c2lnbmF0dXJlLW9mLXRoZS1saWNlbnNl";
    private const string Token = Header + "." + Body + "." + Signature;

    private const string Judge =
        "compose exec -T -e License__Path=/etc/queuey/license/queuey.license.candidate server dotnet Queuey.Server.dll license --format json";

    private const string Licensed = """
        {"edition":"custom","plan":"Team","state":"licensed","licenseId":"lic-42","customer":"Acme","environment":"production",
         "expiresAt":"2027-12-01T00:00:00+00:00","receivedLimit":1000000,"receivedLastDays":1200,"volumeWindowDays":30,
         "installationId":"6f1c2e7a-0d7b-4c55-9a43-2a1b3c4d5e6f","version":"1.0.0","activationCode":"QY1.abc-def_123"}
        """;

    private const string ForAnotherInstallation = """
        {"edition":"free","plan":"Free","state":"free",
         "reason":"The license lic-9 is for another installation than this one (6f1c2e7a-0d7b-4c55-9a43-2a1b3c4d5e6f).",
         "receivedLimit":5000,"receivedLastDays":10,"volumeWindowDays":30,"version":"1.0.0","activationCode":"QY1.abc-def_123"}
        """;

    // Slik en 1.0.1-server svarer om en fil med ukjent nøkkel på en installasjon over Free: reason begynner med volumet,
    // fileReason er fila alene (selfhost-funn 5, 2026-12-14).
    private const string UnknownKeyOverFree = """
        {"edition":"free","plan":"Free","state":"frozen",
         "reason":"The installation received 8,676 events in the last 30 days, and Free covers 5,000. The license is signed with a key this version does not know (queuey-test-1).",
         "fileReason":"The license is signed with a key this version does not know (queuey-test-1).",
         "receivedLimit":5000,"receivedLastDays":8676,"volumeWindowDays":30,"version":"1.0.1","activationCode":"QY1.abc-def_123"}
        """;

    private string LicenseDir => Path.Combine(_dir, "license");
    private string Installed => Path.Combine(LicenseDir, "queuey.license");
    private string Candidate => Path.Combine(LicenseDir, "queuey.license.candidate");

    private async Task<string> LicenseFileWith(string content)
    {
        await RunningInstallation();
        Directory.CreateDirectory(LicenseDir);
        string file = Path.Combine(_root, "downloaded.license");
        File.WriteAllText(file, content);
        return file;
    }

    private static void AssertNoLicenseIn(CliRun run)
    {
        foreach (string part in new[] { Header, Body, Signature })
            Assert.DoesNotContain(part, run.Stdout + run.Stderr);
    }

    [Fact]
    public async Task An_accepted_license_replaces_the_current_one_and_is_shown_as_status_shows_it()
    {
        string file = await LicenseFileWith(Token + "\n");
        File.WriteAllText(Installed, "the old license");
        string? judged = null, inForceWhileJudged = null;
        _docker.License = new DockerResult(0, Licensed, "");
        _docker.LicenseDelay = _ =>
        {
            judged = File.ReadAllText(Candidate);
            inForceWhileJudged = File.ReadAllText(Installed);
            return Task.CompletedTask;
        };

        var run = await Run("server", "license", "install", file, "--dir", _dir);

        Assert.Equal(ExitCodes.Success, run.Exit);
        Assert.Contains(Judge, _docker.Calls);
        Assert.Equal(Token, judged);
        Assert.Equal("the old license", inForceWhileJudged);
        Assert.Equal(Token, File.ReadAllText(Installed));
        Assert.False(File.Exists(Candidate));

        string[] lines = run.Stdout.TrimEnd().Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        Assert.Equal(new[]
        {
            $"Installed the license in {Installed}.",
            "License: Team",
            "  lic-42 for Acme (production), expires 2027-12-01",
            "  Volume over 30 days: 1,200 received events, of 1,000,000 covered",
            "  Activation code: QY1.abc-def_123",
            "The server takes it into use within about a minute, without a restart, and the console's license page shows it from then.",
        }, lines);
        AssertNoLicenseIn(run);
    }

    [Fact]
    public async Task The_server_is_told_to_judge_the_candidate_by_its_path_in_the_container_and_status_still_asks_for_the_license_in_force()
    {
        string file = await LicenseFileWith(Token);
        _docker.License = new DockerResult(0, Licensed, "");

        await Run("server", "license", "install", file, "--dir", _dir);
        await Run("server", "status", "--dir", _dir);

        Assert.Equal(new[] { Judge, License }, _docker.Calls.Where(c => c.Contains("license", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_refused_license_leaves_the_current_one_byte_for_byte_and_removes_the_candidate()
    {
        string file = await LicenseFileWith(Token);
        byte[] current = { 0x65, 0x79, 0x4a, 0x2e, 0x0d, 0x0a, 0xff, 0x00, 0x2e, 0x41 };
        File.WriteAllBytes(Installed, current);
        DateTime touched = File.GetLastWriteTimeUtc(Installed);
        _docker.License = new DockerResult(0, ForAnotherInstallation, "");

        var run = await Run("server", "license", "install", file, "--dir", _dir);

        Assert.Equal(ExitCodes.RuntimeError, run.Exit);
        Assert.Contains("The server does not accept the license: The license lic-9 is for another installation than this one", run.Stderr);
        Assert.Contains("The current license is untouched.", run.Stderr);
        Assert.Contains("queuey server status", run.Stderr);
        Assert.Equal(current, File.ReadAllBytes(Installed));
        Assert.Equal(touched, File.GetLastWriteTimeUtc(Installed));
        Assert.False(File.Exists(Candidate));
        Assert.Equal(new[] { Installed }, Directory.GetFiles(LicenseDir));
        AssertNoLicenseIn(run);
    }

    [Fact]
    public async Task A_refused_license_where_there_was_none_installs_nothing_and_says_so()
    {
        string file = await LicenseFileWith(Token);
        _docker.License = new DockerResult(0, ForAnotherInstallation, "");

        var run = await Run("server", "license", "install", file, "--dir", _dir);

        Assert.Equal(ExitCodes.RuntimeError, run.Exit);
        Assert.Contains("Nothing was installed.", run.Stderr);
        Assert.Empty(Directory.GetFiles(LicenseDir));
    }

    [Fact]
    public async Task A_server_that_cannot_see_the_candidate_is_pointed_at_the_license_mount()
    {
        string file = await LicenseFileWith(Token);
        _docker.License = new DockerResult(0, """{"plan":"Free","state":"free","reason":"No license file.","volumeWindowDays":30}""", "");

        var run = await Run("server", "license", "install", file, "--dir", _dir);

        Assert.Equal(ExitCodes.RuntimeError, run.Exit);
        Assert.Contains("mounts ./license", run.Stderr);
        Assert.False(File.Exists(Installed));
    }

    [Fact]
    public async Task Without_a_running_server_nothing_is_installed_and_it_says_to_start_the_server()
    {
        string file = await LicenseFileWith(Token);
        File.WriteAllText(Installed, "the old license");
        _docker.Ps = Ps(("server", "exited", "", 143), ("migrate", "exited", "", 0));
        _docker.License = new DockerResult(0, Licensed, "");

        var run = await Run("server", "license", "install", file, "--dir", _dir);

        Assert.Equal(ExitCodes.RuntimeError, run.Exit);
        Assert.Contains("The server checks a license before it is installed", run.Stderr);
        Assert.Contains("queuey server start", run.Stderr);
        Assert.DoesNotContain(_docker.Calls, c => c.Contains("license", StringComparison.Ordinal));
        Assert.Equal("the old license", File.ReadAllText(Installed));
        Assert.False(File.Exists(Candidate));
    }

    [Theory]
    [InlineData(2, "", "Unknown command 'license'.", "This server version cannot check a license file")]
    [InlineData(0, "Starting Queuey …", "", "The server's answer to the license check could not be read")]
    [InlineData(0, "[1,2]", "", "The server's answer to the license check could not be read")]
    public async Task An_older_server_or_an_answer_that_cannot_be_read_changes_nothing_and_points_at_the_readme(
        int exit, string stdout, string stderr, string said)
    {
        string file = await LicenseFileWith(Token);
        File.WriteAllText(Installed, "the old license");
        _docker.License = new DockerResult(exit, stdout, stderr);

        var run = await Run("server", "license", "install", file, "--dir", _dir);

        Assert.Equal(ExitCodes.RuntimeError, run.Exit);
        Assert.Contains(said, run.Stderr);
        Assert.Contains("Nothing was changed.", run.Stderr);
        Assert.Contains($"license/README.md in {_dir}", run.Stderr);
        Assert.Equal("the old license", File.ReadAllText(Installed));
        Assert.False(File.Exists(Candidate));
        AssertNoLicenseIn(run);
    }

    [Fact]
    public async Task A_server_that_answers_about_the_license_it_has_and_not_the_offered_file_changes_nothing()
    {
        string file = await LicenseFileWith(Token);
        File.WriteAllText(Installed, "the old license");
        _docker.License = new DockerResult(0, Licensed.Replace("lic-42", "lic-7"), "");

        var run = await Run("server", "license", "install", file, "--dir", _dir, "--json");

        Assert.Equal(ExitCodes.RuntimeError, run.Exit);
        JsonElement error = JsonDocument.Parse(run.Stdout).RootElement.GetProperty("error");
        Assert.Equal("license_check_other_license", error.GetProperty("code").GetString());
        Assert.Contains("not about the offered file", error.GetProperty("message").GetString());
        Assert.Equal("the old license", File.ReadAllText(Installed));
        Assert.False(File.Exists(Candidate));
        AssertNoLicenseIn(run);
    }

    [Fact]
    public async Task A_license_command_that_fails_changes_nothing_and_says_what_the_server_said()
    {
        string file = await LicenseFileWith(Token);
        _docker.License = new DockerResult(1, "", "The license could not be read: the database did not answer.");

        var run = await Run("server", "license", "install", file, "--dir", _dir);

        Assert.Equal(ExitCodes.RuntimeError, run.Exit);
        Assert.Contains("the license was not read. The license could not be read: the database did not answer.", run.Stderr);
        Assert.False(File.Exists(Installed));
        Assert.False(File.Exists(Candidate));
    }

    [Fact]
    public async Task A_server_that_does_not_answer_in_time_changes_nothing_and_leaves_no_candidate()
    {
        string file = await LicenseFileWith(Token);
        File.WriteAllText(Installed, "the old license");
        _docker.License = new DockerResult(0, Licensed, "");
        _docker.LicenseDelay = ct => Task.Delay(Timeout.InfiniteTimeSpan, ct);
        TimeSpan before = ServerLicense.Timeout;
        ServerLicense.Timeout = TimeSpan.FromMilliseconds(200);
        try
        {
            var run = await Run("server", "license", "install", file, "--dir", _dir);

            Assert.Equal(ExitCodes.RuntimeError, run.Exit);
            Assert.Contains("did not answer the license check within 0.2 seconds", run.Stderr);
            Assert.Equal("the old license", File.ReadAllText(Installed));
            Assert.False(File.Exists(Candidate));
        }
        finally
        {
            ServerLicense.Timeout = before;
        }
    }

    [Fact]
    public async Task A_frozen_installation_gets_the_license_and_is_told_it_stays_frozen()
    {
        string file = await LicenseFileWith(Token);
        _docker.License = new DockerResult(0, """
            {"edition":"custom","plan":"Team","state":"frozen","licenseId":"lic-42","customer":"Acme","environment":"production",
             "reason":"The installation received 2,000,000 events in the last 30 days, and Team covers 1,000,000.",
             "expiresAt":"2027-12-01T00:00:00+00:00","receivedLimit":1000000,"receivedLastDays":2000000,"volumeWindowDays":30}
            """, "");

        var run = await Run("server", "license", "install", file, "--dir", _dir);

        Assert.Equal(ExitCodes.Success, run.Exit);
        Assert.Equal(Token, File.ReadAllText(Installed));
        Assert.Contains("License: Team, frozen. The installation received 2,000,000 events in the last 30 days, and Team covers 1,000,000.", run.Stdout);
        Assert.Contains("The license is installed, but the installation is frozen", run.Stdout);
    }

    [Fact]
    public async Task A_license_in_grace_is_installed_and_says_it_has_expired_and_until_when_it_counts()
    {
        string file = await LicenseFileWith(Token);
        _docker.License = new DockerResult(0, """
            {"edition":"custom","plan":"Team","state":"grace","licenseId":"lic-42","customer":"Acme","environment":"production",
             "expiresAt":"2026-11-20T00:00:00+00:00","graceEndsAt":"2026-12-20T00:00:00+00:00","volumeWindowDays":30}
            """, "");

        var run = await Run("server", "license", "install", file, "--dir", _dir);

        Assert.Equal(ExitCodes.Success, run.Exit);
        Assert.Equal(Token, File.ReadAllText(Installed));
        Assert.Contains("License: Team, expired, counts until 2026-12-20", run.Stdout);
        Assert.Contains("The license is installed, but it has expired; it counts until 2026-12-20. Renew it on the Self-hosted tab in the Queuey console.", run.Stdout);
    }

    [Fact]
    public async Task A_license_with_blank_lines_around_it_is_installed_as_the_license_alone_over_a_candidate_left_behind()
    {
        string file = await LicenseFileWith("\r\n  " + Token + "  \r\n\r\n");
        File.WriteAllText(Candidate, "left by a run that was killed");
        _docker.License = new DockerResult(0, Licensed, "");

        var run = await Run("server", "license", "install", file, "--dir", _dir);

        Assert.Equal(ExitCodes.Success, run.Exit);
        Assert.Equal(Token, File.ReadAllText(Installed));
        Assert.False(File.Exists(Candidate));
    }

    [Fact]
    public async Task Json_on_success_is_one_object_with_the_path_and_the_servers_license_unchanged()
    {
        string file = await LicenseFileWith(Token);
        _docker.License = new DockerResult(0, Licensed, "");

        var run = await Run("server", "license", "install", file, "--dir", _dir, "--json");

        Assert.Equal(ExitCodes.Success, run.Exit);
        Assert.Equal("", run.Stderr);
        using var answer = JsonDocument.Parse(run.Stdout);
        using var server = JsonDocument.Parse(Licensed);
        Assert.True(answer.RootElement.GetProperty("installed").GetBoolean());
        Assert.Equal(Installed, answer.RootElement.GetProperty("path").GetString());
        Assert.True(JsonElement.DeepEquals(server.RootElement, answer.RootElement.GetProperty("license")), run.Stdout);
        AssertNoLicenseIn(run);
    }

    [Fact]
    public async Task Json_on_a_refusal_is_the_usual_error_with_the_servers_reason()
    {
        string file = await LicenseFileWith(Token);
        _docker.License = new DockerResult(0, ForAnotherInstallation, "");

        var run = await Run("server", "license", "install", file, "--dir", _dir, "--json");

        Assert.Equal(ExitCodes.RuntimeError, run.Exit);
        Assert.Equal("", run.Stderr);
        using var answer = JsonDocument.Parse(run.Stdout);
        JsonElement error = answer.RootElement.GetProperty("error");
        Assert.Equal("license_refused", error.GetProperty("code").GetString());
        Assert.StartsWith("The license lic-9 is for another installation", error.GetProperty("reason").GetString());
        Assert.Equal("free", error.GetProperty("license").GetProperty("state").GetString());
        AssertNoLicenseIn(run);
    }

    [Fact]
    public async Task A_refused_license_is_explained_by_the_file_alone_when_the_server_says_so()
    {
        string file = await LicenseFileWith(Token);
        _docker.License = new DockerResult(0, UnknownKeyOverFree, "");

        var run = await Run("server", "license", "install", file, "--dir", _dir);

        Assert.Equal(ExitCodes.RuntimeError, run.Exit);
        Assert.Contains("The server does not accept the license: The license is signed with a key this version does not know (queuey-test-1).", run.Stderr);
        Assert.DoesNotContain("covers", run.Stderr);
        Assert.False(File.Exists(Candidate));
        AssertNoLicenseIn(run);
    }

    [Fact]
    public async Task Json_on_a_refusal_gives_the_files_own_reason_when_the_server_says_so()
    {
        string file = await LicenseFileWith(Token);
        _docker.License = new DockerResult(0, UnknownKeyOverFree, "");

        var run = await Run("server", "license", "install", file, "--dir", _dir, "--json");

        Assert.Equal(ExitCodes.RuntimeError, run.Exit);
        using var answer = JsonDocument.Parse(run.Stdout);
        JsonElement error = answer.RootElement.GetProperty("error");
        Assert.Equal("license_refused", error.GetProperty("code").GetString());
        Assert.Equal("The license is signed with a key this version does not know (queuey-test-1).", error.GetProperty("reason").GetString());
        AssertNoLicenseIn(run);
    }

    [Fact]
    public async Task Json_on_a_file_that_is_not_a_license_is_the_usual_usage_error()
    {
        string file = await LicenseFileWith("SECRET-CONTENT of some other file");

        var run = await Run("server", "license", "install", file, "--dir", _dir, "--json");

        Assert.Equal(ExitCodes.Usage, run.Exit);
        Assert.Equal("", run.Stderr);
        using var answer = JsonDocument.Parse(run.Stdout);
        Assert.Equal("not_a_license", answer.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.DoesNotContain("SECRET-CONTENT", run.Stdout);
    }

    public static TheoryData<string, string, string> FilesThatAreNotLicenses() => new()
    {
        // innhold, feilkode, det feilen sier
        { "", "file_empty", "is empty" },
        { " \r\n\t\n", "file_empty", "is empty" },
        { Header + "." + Body, "not_a_license", "through the activation link in this installation's console, or from the Self-hosted tab in the Queuey console" },
        { Token + "." + Signature, "not_a_license", "three base64url parts separated by dots" },
        { Header + ".." + Signature, "not_a_license", "is not a license file" },
        { Header + "." + Body + "=." + Signature, "not_a_license", "is not a license file" },
        { Header + "\n." + Body + "." + Signature, "not_a_license", "is not a license file" },
        { "{\"license\":\"" + Token + "\"}", "not_a_license", "is not a license file" },
        { Token + new string('A', 64 * 1024), "file_too_large", "at most 64 KB" },
    };

    [Theory]
    [MemberData(nameof(FilesThatAreNotLicenses))]
    public async Task A_file_that_is_not_a_license_is_a_usage_error_that_changes_nothing_and_never_shows_it(string content, string code, string said)
    {
        string file = await LicenseFileWith(content);
        File.WriteAllText(Installed, "the old license");

        var text = await Run("server", "license", "install", file, "--dir", _dir);
        var json = await Run("server", "license", "install", file, "--dir", _dir, "--json");

        Assert.Equal(ExitCodes.Usage, text.Exit);
        Assert.Contains(said, text.Stderr);
        Assert.Equal(code, JsonDocument.Parse(json.Stdout).RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.Empty(_docker.Calls);
        Assert.Equal("the old license", File.ReadAllText(Installed));
        Assert.False(File.Exists(Candidate));
        AssertNoLicenseIn(text);
        AssertNoLicenseIn(json);
    }

    [Fact]
    public async Task A_file_that_does_not_exist_is_a_usage_error_and_a_license_pasted_in_its_place_is_not_shown()
    {
        await RunningInstallation();

        var missing = await Run("server", "license", "install", Path.Combine(_root, "nowhere.license"), "--dir", _dir);
        var pasted = await Run("server", "license", "install", Token, "--dir", _dir);

        Assert.Equal(ExitCodes.Usage, missing.Exit);
        Assert.Contains($"There is no license file at '{Path.Combine(_root, "nowhere.license")}'", missing.Stderr);
        Assert.Equal(ExitCodes.Usage, pasted.Exit);
        Assert.Contains("is a license itself, not the path to a license file", pasted.Stderr);
        Assert.DoesNotContain(Token[..3], pasted.Stderr);
        AssertNoLicenseIn(pasted);
        Assert.Empty(_docker.Calls);
    }

    [Fact]
    public async Task Install_without_a_file_is_a_usage_error()
    {
        await RunningInstallation();

        var run = await Run("server", "license", "install", "--dir", _dir);

        Assert.Equal(ExitCodes.Usage, run.Exit);
        Assert.Contains("Missing the license file", run.Stderr);
    }

    [Fact]
    public async Task Renew_says_it_is_done_in_the_console_and_how_the_new_file_is_installed()
    {
        var text = await Run("server", "license", "renew");
        var json = await Run("server", "license", "renew", "--json");

        Assert.Equal(ExitCodes.Usage, text.Exit);
        Assert.Contains("renewed on the Self-hosted tab in the Queuey console", text.Stderr);
        Assert.Contains("Self-hosted tab", text.Stderr);
        Assert.Contains("queuey server license install <file>", text.Stderr);
        Assert.Equal(ExitCodes.Usage, json.Exit);
        Assert.Equal("renew_in_console", JsonDocument.Parse(json.Stdout).RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.Empty(_docker.Calls);
    }

    [Theory]
    [InlineData("add")]
    [InlineData("uninstall")]
    public async Task License_with_an_unknown_verb_lists_install_and_says_that_none_shows_the_license(string verb)
    {
        var run = await Run("server", "license", verb);

        Assert.Equal(ExitCodes.Usage, run.Exit);
        Assert.Contains("Expected: install, or none to show the license.", run.Stderr);
        Assert.Empty(_docker.Calls);
    }

    // ── server license uten verb: lisensen (2026-12-07) ─────────────────

    // Ordlyden er serverens egen (Queuey.Server license). Den står her ordrett, ikke som konstanten, så en endring i CLI-en
    // feiler her; scripts/check-queuey-vectors.sh feiler når serveren og CLI-en er uenige.
    private const string CountedJustNowLine =
        "  Usage was counted just now. The running server may still be frozen until its next daily count.";

    private const string FreeUnderTheLimit = """
        {"edition":"free","plan":"Free","state":"free","receivedLimit":5000,"receivedLastDays":1200,"volumeWindowDays":30,
         "installationId":"6f1c2e7a-0d7b-4c55-9a43-2a1b3c4d5e6f","version":"1.0.1","activationCode":"QY1.abc-def_123"}
        """;

    private static string[] Lines(CliRun run) => run.Stdout.TrimEnd().Split('\n').Select(l => l.TrimEnd('\r')).ToArray();

    [Fact]
    public async Task License_alone_shows_the_entitlement_and_after_the_volume_that_usage_was_counted_just_now()
    {
        await RunningInstallation();
        _docker.License = new DockerResult(0, FreeUnderTheLimit, "");

        var run = await Run("server", "license", "--dir", _dir);

        Assert.Equal(ExitCodes.Success, run.Exit);
        Assert.Equal("", run.Stderr);
        Assert.Equal(new[] { License }, _docker.Calls.Where(c => c.Contains("license", StringComparison.Ordinal)));
        Assert.Equal(new[]
        {
            "License entitlement: Free",
            "  Volume over 30 days: 1,200 received events, of 5,000 covered",
            CountedJustNowLine,
            "  Activation code: QY1.abc-def_123",
        }, Lines(run));
    }

    // Produkteier, 2026-12-07: første linje sier hva lisensen gir, ikke om serveren er fryst. Kommandoen teller selv, så
    // «frozen» i svaret er dens egen dom og ikke tilstanden serveren står i; grunnen og tallene står.
    [Fact]
    public async Task License_alone_names_the_entitlement_and_leaves_the_freeze_to_the_line_about_the_running_server()
    {
        await RunningInstallation();
        _docker.License = new DockerResult(0, FrozenFree, "");

        var run = await Run("server", "license", "--dir", _dir);

        Assert.Equal(ExitCodes.Success, run.Exit);
        Assert.Equal(new[]
        {
            "License entitlement: Free. The installation received 7,412 events in the last 30 days, and Free covers 5,000. No license file.",
            "  Volume over 30 days: 7,412 received events, of 5,000 covered",
            "  Usage was counted just now. The running server may still be frozen until its next daily count.",
            "  Activation code: QY1.abc-def_123",
        }, Lines(run));
        Assert.DoesNotContain(", frozen", run.Stdout);
    }

    [Fact]
    public void Status_still_says_License_and_frozen_and_not_the_line_about_the_daily_count()
    {
        var lines = ServerCommand.LicenseLines(ServerLicense.Parse(FrozenFree)).ToArray();

        Assert.StartsWith("License: Free, frozen. ", lines[0]);
        Assert.DoesNotContain(lines, l => l.Contains("Usage was counted just now", StringComparison.Ordinal));
    }

    [Fact]
    public async Task License_alone_keeps_the_grace_of_an_expired_license_in_the_entitlement()
    {
        await RunningInstallation();
        _docker.License = new DockerResult(0,
            """{"edition":"registered","plan":"Registered","state":"grace","graceEndsAt":"2027-01-05T00:00:00+00:00","receivedLimit":25000,"receivedLastDays":10,"volumeWindowDays":30,"activationCode":"QY1.abc-def_123"}""", "");

        var run = await Run("server", "license", "--dir", _dir);

        Assert.Equal("License entitlement: Registered, expired, counts until 2027-01-05", Lines(run)[0]);
    }

    [Theory]
    // Uten grense er det ingenting å være uenige om; uten et telt volum heller ikke. Samme vilkår som serveren.
    [InlineData("""{"edition":"custom","plan":"Unlimited","state":"licensed","licenseId":"lic-42","customer":"Acme","environment":"production","expiresAt":"2027-12-01T00:00:00+00:00","receivedLastDays":2000000,"volumeWindowDays":30,"activationCode":"QY1.abc-def_123"}""",
        "  Volume over 30 days: 2,000,000 received events, with no limit")]
    [InlineData("""{"edition":"free","plan":"Free","state":"free","receivedLimit":5000,"volumeWindowDays":30,"activationCode":"QY1.abc-def_123"}""",
        "  Volume over 30 days: not counted yet, of 5,000 covered")]
    public async Task License_alone_says_nothing_about_the_daily_count_without_both_a_limit_and_a_counted_volume(string answer, string volume)
    {
        await RunningInstallation();
        _docker.License = new DockerResult(0, answer, "");

        var run = await Run("server", "license", "--dir", _dir);

        Assert.Equal(ExitCodes.Success, run.Exit);
        Assert.Contains(volume, Lines(run));
        Assert.Equal("  Activation code: QY1.abc-def_123", Lines(run)[^1]);
        Assert.DoesNotContain("Usage was counted just now", run.Stdout);
    }

    [Fact]
    public async Task License_alone_with_json_is_the_servers_object_unchanged()
    {
        await RunningInstallation();
        _docker.License = new DockerResult(0, FrozenFree, "");

        var run = await Run("server", "license", "--dir", _dir, "--json");

        Assert.Equal(ExitCodes.Success, run.Exit);
        Assert.Equal("", run.Stderr);
        using var answer = JsonDocument.Parse(run.Stdout);
        using var server = JsonDocument.Parse(FrozenFree);
        Assert.True(JsonElement.DeepEquals(server.RootElement, answer.RootElement.GetProperty("license")), run.Stdout);
    }

    [Fact]
    public async Task License_alone_without_a_running_server_fails_and_says_to_start_it()
    {
        await Init();
        _docker.Ps = Ps(("server", "exited", "", 143), ("migrate", "exited", "", 0));
        _docker.License = new DockerResult(0, FrozenFree, "");

        var text = await Run("server", "license", "--dir", _dir);
        var json = await Run("server", "license", "--dir", _dir, "--json");

        Assert.Equal(ExitCodes.RuntimeError, text.Exit);
        Assert.Equal("", text.Stdout);
        Assert.Contains("The installation's license was not read, because the server is not running.", text.Stderr);
        Assert.Contains("Start it with `queuey server start`.", text.Stderr);
        Assert.Equal(ExitCodes.RuntimeError, json.Exit);
        Assert.Equal("server_not_running", JsonDocument.Parse(json.Stdout).RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.DoesNotContain(_docker.Calls, c => c.Contains("license", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(2, "", "Unknown command 'license'.", "The installation's license was not available from this server version.", "queuey server upgrade --version <v>")]
    [InlineData(1, "", "The license could not be read: the database did not answer.",
        "The installation's license was not read. The license could not be read: the database did not answer.", "queuey server logs server")]
    [InlineData(0, "Starting Queuey …", "", "The installation's license was not read: the server's answer is not a license.", "queuey server logs server")]
    public async Task License_alone_fails_with_the_reason_when_the_server_cannot_tell_its_license(
        int exit, string stdout, string stderr, string said, string action)
    {
        await RunningInstallation();
        _docker.License = new DockerResult(exit, stdout, stderr);

        var run = await Run("server", "license", "--dir", _dir);

        Assert.Equal(ExitCodes.RuntimeError, run.Exit);
        Assert.Equal("", run.Stdout);
        Assert.Contains(said, run.Stderr);
        Assert.Contains(action, run.Stderr);
    }

    [Fact]
    public async Task License_alone_fails_when_the_server_does_not_answer_in_time()
    {
        await RunningInstallation();
        _docker.LicenseDelay = ct => Task.Delay(Timeout.InfiniteTimeSpan, ct);
        TimeSpan before = ServerLicense.Timeout;
        ServerLicense.Timeout = TimeSpan.FromMilliseconds(200);
        try
        {
            var run = await Run("server", "license", "--dir", _dir);

            Assert.Equal(ExitCodes.RuntimeError, run.Exit);
            Assert.Contains("The installation's license was not read: the server did not answer within 0.2 seconds.", run.Stderr);
        }
        finally
        {
            ServerLicense.Timeout = before;
        }
    }

    [Fact]
    public async Task License_alone_on_a_folder_without_an_installation_says_how_to_make_one()
    {
        var run = await Run("server", "license", "--dir", _dir);

        Assert.Equal(ExitCodes.Configuration, run.Exit);
        Assert.Contains("`queuey server init`", run.Stderr);
    }

    [Fact]
    public async Task Install_on_a_folder_without_an_installation_says_how_to_make_one()
    {
        string file = Path.Combine(_root, "downloaded.license");
        Directory.CreateDirectory(_root);
        File.WriteAllText(file, Token);

        var run = await Run("server", "license", "install", file, "--dir", _dir);

        Assert.Equal(ExitCodes.Configuration, run.Exit);
        Assert.Contains("`queuey server init`", run.Stderr);
        Assert.False(Directory.Exists(_dir));
    }
}
