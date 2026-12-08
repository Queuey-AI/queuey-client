using Queuey.Client.Cli;
using Queuey.Server.Hosting;

namespace Queuey.Client.Cli.Tests;

/// <summary>
/// The Queuey Self-Hosted License Terms (2026-12-07): a package whose <c>terms-version</c> names a version is set up or
/// upgraded only when the person accepts that version, by typing accept at a terminal or with <c>--accept-terms</c>. The
/// acceptance is the line <c>QUEUEY_ACCEPT_TERMS=&lt;version&gt;</c> in <c>.env</c>, and nothing else is kept or sent.
/// </summary>
public sealed partial class ServerCommandTests
{
    private const string Terms = "selfhost-1.0";

    private const string TermsQuestion =
        "Queuey Self-Hosted is licensed under the Queuey Self-Hosted License Terms, version selfhost-1.0:\n" +
        "  https://queuey.ai/legal/self-hosted\n" +
        "Type accept to accept them for this installation: ";

    private const string UpgradeQuestion =
        "Before upgrading this installation, read the Queuey Self-Hosted License Terms (selfhost-1.0):\n" +
        "https://queuey.ai/legal/self-hosted\n" +
        "To accept these terms and continue, type accept: ";

    private const string NotAcceptedWithoutATerminal =
        "Queuey Self-Hosted License Terms (selfhost-1.0) have not been accepted. Read them at https://queuey.ai/legal/self-hosted, " +
        "then run the command again with --accept-terms selfhost-1.0. No setup changes were made.";

    private const string InitNotAccepted =
        "Queuey Self-Hosted License Terms (selfhost-1.0) were not accepted. Nothing was set up. Read them at https://queuey.ai/legal/self-hosted, " +
        "then run queuey server init again and type accept, or give --accept-terms selfhost-1.0.";

    private const string UpgradeNotAccepted =
        "Queuey Self-Hosted License Terms (selfhost-1.0) were not accepted. Nothing was upgraded, and the installation is as it was. " +
        "Read them at https://queuey.ai/legal/self-hosted, then run queuey server upgrade --version 1.2.0 again and type accept.";

    // Meldingen og →-linjen, som CLI-en skriver dem.
    private static string AnotherVersion(string nothing) =>
        $"Queuey Self-Hosted License Terms (selfhost-1.0) have not been accepted: --accept-terms names another version. {nothing}\n" +
        "  → Read them at https://queuey.ai/legal/self-hosted, then run the command again with --accept-terms selfhost-1.0.";

    // En pakke som serverens: compose.yaml krever linjen, og terms-version sier hvilken versjon.
    private static Dictionary<string, string> TermsPackage(string version, string terms = Terms)
    {
        Dictionary<string, string> files = Package(version, "README.md");
        files["compose.yaml"] = $"name: queuey # {version}\n# QUEUEY_ACCEPT_TERMS=${{QUEUEY_ACCEPT_TERMS:?Read the terms}}";
        files["terms-version"] = terms + "\n";
        return files;
    }

    private string Env(string name) => ServerFolder.ReadEnv(Path.Combine(_dir, ".env")).TryGetValue(name, out string? value) ? value : "(none)";

    private string ComposeFile => File.ReadAllText(Path.Combine(_dir, "compose.yaml"));

    private void Answers(params string[] answers)
    {
        var queue = new Queue<string>(answers);
        ServerCommand.IsTerminal = () => true;
        ServerCommand.ReadLine = () => queue.Count > 0 ? queue.Dequeue() : throw new InvalidOperationException("Asked once more than answered.");
    }

    // ── init ────────────────────────────────────────────────────────────

    [Fact]
    public async Task Init_without_a_terminal_or_accept_terms_fails_says_what_is_missing_and_where_the_terms_are()
    {
        _docker.Images["ghcr.io/queuey-ai/server:1.2.0"] = TermsPackage("1.2.0");

        var run = await Run("server", "init", "--version", "1.2.0", "--dir", _dir);

        Assert.Equal(ExitCodes.Usage, run.Exit);
        Assert.Equal(NotAcceptedWithoutATerminal, run.Stderr.Trim());
        Assert.False(Directory.Exists(_dir));
        Assert.Contains("rm container-1", _docker.Calls);
    }

    [Theory]
    [InlineData("")]
    [InlineData("yes")]
    [InlineData("Accept")]
    [InlineData("I accept")]
    public async Task At_a_terminal_only_the_word_accept_accepts_and_anything_else_leaves_no_installation(string answer)
    {
        _docker.Images["ghcr.io/queuey-ai/server:1.2.0"] = TermsPackage("1.2.0");
        Answers(answer);

        var run = await Run("server", "init", "--version", "1.2.0", "--dir", _dir);

        Assert.Equal(ExitCodes.Usage, run.Exit);
        Assert.Contains(TermsQuestion, run.Stdout.Replace("\r\n", "\n"));
        Assert.Contains(InitNotAccepted + "\n", run.Stdout.Replace("\r\n", "\n"));
        Assert.DoesNotContain("Your email", run.Stdout);
        Assert.False(Directory.Exists(_dir));
    }

    [Fact]
    public async Task At_a_terminal_accept_writes_the_accepted_version_in_env_and_the_email_is_asked_after()
    {
        _docker.Images["ghcr.io/queuey-ai/server:1.2.0"] = TermsPackage("1.2.0");
        Answers("accept", "me@example.com");

        var run = await Run("server", "init", "--version", "1.2.0", "--dir", _dir);

        Assert.Equal(ExitCodes.Success, run.Exit);
        Assert.Equal(Terms, Env("QUEUEY_ACCEPT_TERMS"));
        Assert.Equal("1.2.0", Env("QUEUEY_VERSION"));
        Assert.Equal("me@example.com", new ServerFolder(_dir).State!.DeveloperEmail);
        string stdout = run.Stdout.Replace("\r\n", "\n");
        Assert.True(stdout.IndexOf(TermsQuestion, StringComparison.Ordinal) < stdout.IndexOf("Your email", StringComparison.Ordinal), stdout);
        Assert.Equal(Terms, File.ReadAllText(Path.Combine(_dir, "terms-version")).Trim());
    }

    [Fact]
    public async Task Accept_terms_with_the_required_version_sets_up_without_a_terminal()
    {
        _docker.Images["ghcr.io/queuey-ai/server:1.2.0"] = TermsPackage("1.2.0");

        var run = await Run("server", "init", "--version", "1.2.0", "--dir", _dir, "--accept-terms", Terms);

        Assert.Equal(ExitCodes.Success, run.Exit);
        Assert.Equal(Terms, Env("QUEUEY_ACCEPT_TERMS"));
        Assert.DoesNotContain("Type accept", run.Stdout);
    }

    [Fact]
    public async Task Accept_terms_with_another_version_fails_and_names_the_version_the_package_requires()
    {
        _docker.Images["ghcr.io/queuey-ai/server:1.2.0"] = TermsPackage("1.2.0");
        Answers(); // Flagget gjelder også i en terminal; ingen spørres.

        var run = await Run("server", "init", "--version", "1.2.0", "--dir", _dir, "--accept-terms", "selfhost-0.9");

        Assert.Equal(ExitCodes.Usage, run.Exit);
        Assert.Equal(AnotherVersion("Nothing was set up."), run.Stderr.Replace("\r\n", "\n").Trim());
        Assert.DoesNotContain("selfhost-0.9", run.Stderr); // det som ble gitt, vises ikke; det kan være limt inn feil
        Assert.False(Directory.Exists(_dir));
    }

    [Fact]
    public async Task Upgrade_with_accept_terms_naming_another_version_upgrades_nothing_and_says_so()
    {
        await Init();
        _docker.Images["ghcr.io/queuey-ai/server:1.2.0"] = TermsPackage("1.2.0");
        string env = File.ReadAllText(Path.Combine(_dir, ".env"));

        var run = await Upgrade("--version", "1.2.0", "--accept-terms", "selfhost-0.9");

        Assert.Equal(ExitCodes.Usage, run.Exit);
        Assert.Equal(AnotherVersion("Nothing was upgraded."), run.Stderr.Replace("\r\n", "\n").Trim());
        Assert.Equal(env, File.ReadAllText(Path.Combine(_dir, ".env")));
        Assert.DoesNotContain(_docker.Calls, c => c.Contains("backup", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Accept_terms_without_a_version_is_refused_before_any_image_is_read()
    {
        var run = await Run("server", "init", "--version", "1.2.0", "--dir", _dir, "--accept-terms");

        Assert.Equal(ExitCodes.Usage, run.Exit);
        Assert.Contains("--accept-terms takes the version", run.Stderr);
        Assert.DoesNotContain(_docker.Calls, c => c.StartsWith("create", StringComparison.Ordinal) || c.StartsWith("image", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_package_without_terms_version_asks_nothing_and_writes_no_acceptance()
    {
        Answers("", ""); // bare e-posten, med standarden, i hver av de to

        var asked = await Run("server", "init", "--version", "1.0.0", "--dir", _dir);
        var flagged = await Run("server", "init", "--version", "1.0.0", "--dir", _dir + "-2", "--accept-terms", Terms);

        Assert.Equal(ExitCodes.Success, asked.Exit);
        Assert.Equal(ExitCodes.Success, flagged.Exit);
        Assert.DoesNotContain("Type accept", asked.Stdout);
        Assert.Contains("Your email", asked.Stdout);
        Assert.Equal("(none)", Env("QUEUEY_ACCEPT_TERMS"));
        Assert.False(ServerFolder.ReadEnv(Path.Combine(_dir + "-2", ".env")).ContainsKey("QUEUEY_ACCEPT_TERMS"));
    }

    // ── upgrade ─────────────────────────────────────────────────────────

    private async Task<CliRun> Upgrade(params string[] more)
    {
        var api = new FakeQueuey(me: "{}", tenants: """[{"publicId":"ten_1","queues":[]}]""");
        _docker.Ps = Ps(("server", "running", "healthy", 0), ("migrate", "exited", "", 0));
        return await CliHarness.RunAsync(() => CliEntry.RunAsync(new[] { "server", "upgrade", "--dir", _dir, "--no-test" }.Concat(more).ToArray()), api.Handler);
    }

    [Fact]
    public async Task Upgrade_to_a_version_that_requires_the_terms_needs_accept_terms_without_a_terminal_and_changes_nothing_without_it()
    {
        await Init();
        _docker.Images["ghcr.io/queuey-ai/server:1.2.0"] = TermsPackage("1.2.0");
        string env = File.ReadAllText(Path.Combine(_dir, ".env"));

        var run = await Upgrade("--version", "1.2.0");

        Assert.Equal(ExitCodes.Usage, run.Exit);
        Assert.Contains(NotAcceptedWithoutATerminal, run.Stderr);
        Assert.Equal(env, File.ReadAllText(Path.Combine(_dir, ".env")));
        Assert.Equal("name: queuey # 1.0.0", ComposeFile);
        Assert.DoesNotContain(_docker.Calls, c => c.Contains("backup", StringComparison.Ordinal) || c == "compose up -d");
    }

    [Theory]
    [InlineData("")]
    [InlineData("no")]
    public async Task At_a_terminal_a_no_to_new_terms_ends_the_upgrade_before_the_backup_and_changes_nothing(string answer)
    {
        await Init();
        _docker.Images["ghcr.io/queuey-ai/server:1.2.0"] = TermsPackage("1.2.0");
        string env = File.ReadAllText(Path.Combine(_dir, ".env"));
        Answers(answer);

        var run = await Upgrade("--version", "1.2.0");

        Assert.Equal(ExitCodes.Usage, run.Exit);
        Assert.Contains(UpgradeQuestion, run.Stdout.Replace("\r\n", "\n"));
        Assert.DoesNotContain("Type accept", run.Stdout);
        Assert.Contains(UpgradeNotAccepted + "\n", run.Stdout.Replace("\r\n", "\n"));
        Assert.Equal(env, File.ReadAllText(Path.Combine(_dir, ".env")));
        Assert.Equal("name: queuey # 1.0.0", ComposeFile);
        Assert.False(File.Exists(Path.Combine(_dir, "terms-version")));
        Assert.DoesNotContain(_docker.Calls, c => c.Contains("backup", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Upgrade_with_the_terms_accepted_writes_the_line_and_compose_reads_the_new_package()
    {
        await Init();
        _docker.Images["ghcr.io/queuey-ai/server:1.2.0"] = TermsPackage("1.2.0");
        Answers("accept");
        ServerCommand.ReadSecret = _ => ""; // start spør om passordet i en terminal; Enter gir et generert

        var run = await Upgrade("--version", "1.2.0");

        Assert.Equal(ExitCodes.Success, run.Exit);
        Assert.Contains(UpgradeQuestion, run.Stdout.Replace("\r\n", "\n"));
        Assert.Equal(Terms, Env("QUEUEY_ACCEPT_TERMS"));
        Assert.Equal("1.2.0", Env("QUEUEY_VERSION"));
        Assert.StartsWith("name: queuey # 1.2.0", ComposeFile);
        // Den falske Compose avviser enhver compose-kommando uten linjen, som den ekte.
        Assert.Contains("compose run --rm migrate migrate plan", _docker.Calls);
        Assert.Contains("compose up -d", _docker.Calls);
    }

    // Uten linjen kan ikke Compose lese den nye compose.yaml, og status og stop ville feilet. Pakkefilene skrives i ordnet
    // rekkefølge, og .env.example kommer før compose.yaml; en mappe i veien for den stopper byttet før compose.yaml.
    [Fact]
    public async Task Upgrade_writes_the_accepted_terms_in_env_before_it_swaps_compose_yaml()
    {
        await Init();
        _docker.Images["ghcr.io/queuey-ai/server:1.2.0"] = TermsPackage("1.2.0");
        File.Delete(Path.Combine(_dir, ".env.example"));
        Directory.CreateDirectory(Path.Combine(_dir, ".env.example"));

        await Assert.ThrowsAnyAsync<Exception>(() => Upgrade("--version", "1.2.0", "--accept-terms", Terms));

        Assert.Equal(Terms, Env("QUEUEY_ACCEPT_TERMS"));
        Assert.Equal("name: queuey # 1.0.0", ComposeFile);
    }

    [Fact]
    public async Task Upgrade_between_versions_with_the_same_terms_asks_nothing()
    {
        _docker.Images["ghcr.io/queuey-ai/server:1.2.0"] = TermsPackage("1.2.0");
        _docker.Images["ghcr.io/queuey-ai/server:1.3.0"] = TermsPackage("1.3.0");
        var init = await Run("server", "init", "--version", "1.2.0", "--dir", _dir, "--accept-terms", Terms);
        Assert.Equal(ExitCodes.Success, init.Exit);

        var run = await Upgrade("--version", "1.3.0");

        Assert.Equal(ExitCodes.Success, run.Exit);
        Assert.DoesNotContain("type accept", run.Stdout, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(Terms, Env("QUEUEY_ACCEPT_TERMS"));
        Assert.StartsWith("name: queuey # 1.3.0", ComposeFile);
    }

    [Fact]
    public async Task Upgrade_to_a_new_version_of_the_terms_replaces_the_accepted_one()
    {
        _docker.Images["ghcr.io/queuey-ai/server:1.2.0"] = TermsPackage("1.2.0");
        _docker.Images["ghcr.io/queuey-ai/server:1.3.0"] = TermsPackage("1.3.0", "selfhost-2.0");
        Assert.Equal(ExitCodes.Success, (await Run("server", "init", "--version", "1.2.0", "--dir", _dir, "--accept-terms", Terms)).Exit);

        var refused = await Upgrade("--version", "1.3.0");
        var run = await Upgrade("--version", "1.3.0", "--accept-terms", "selfhost-2.0");

        Assert.Equal(ExitCodes.Usage, refused.Exit);
        Assert.Contains("Queuey Self-Hosted License Terms (selfhost-2.0) have not been accepted.", refused.Stderr);
        Assert.Contains("--accept-terms selfhost-2.0", refused.Stderr);
        Assert.Equal(ExitCodes.Success, run.Exit);
        Assert.Equal("selfhost-2.0", Env("QUEUEY_ACCEPT_TERMS"));
        Assert.Single(File.ReadAllLines(Path.Combine(_dir, ".env")), l => l.StartsWith("QUEUEY_ACCEPT_TERMS=", StringComparison.Ordinal));
    }

    // ── serverens exit code 5 ───────────────────────────────────────────

    [Fact]
    public async Task Start_says_the_terms_are_not_accepted_when_migrate_refused_with_exit_code_5()
    {
        _docker.Images["ghcr.io/queuey-ai/server:1.2.0"] = TermsPackage("1.2.0");
        Assert.Equal(ExitCodes.Success, (await Run("server", "init", "--version", "1.2.0", "--dir", _dir, "--accept-terms", Terms)).Exit);
        _docker.Fail.Add("compose up -d");
        _docker.Ps = Ps(("migrate", "exited", "", 5), ("postgres", "running", "healthy", 0));

        var run = await Run("server", "start", "--dir", _dir);

        Assert.Equal(ExitCodes.Configuration, run.Exit);
        Assert.Contains("migrate did not start: the installation has not accepted the Queuey Self-Hosted License Terms, version selfhost-1.0", run.Stderr);
        Assert.Contains($"set QUEUEY_ACCEPT_TERMS=selfhost-1.0 in {Path.Combine(_dir, ".env")}", run.Stderr);
        Assert.DoesNotContain("did not start the installation", run.Stderr);
    }

    [Fact]
    public async Task Start_does_not_wait_for_a_server_that_refused_with_exit_code_5()
    {
        _docker.Images["ghcr.io/queuey-ai/server:1.2.0"] = TermsPackage("1.2.0");
        Assert.Equal(ExitCodes.Success, (await Run("server", "init", "--version", "1.2.0", "--dir", _dir, "--accept-terms", Terms)).Exit);
        _docker.Ps = Ps(("server", "restarting", "", 5), ("migrate", "exited", "", 0));

        var run = await Run("server", "start", "--dir", _dir);

        Assert.Equal(ExitCodes.Configuration, run.Exit);
        Assert.Contains("server did not start: the installation has not accepted", run.Stderr);
    }

    [Fact]
    public async Task An_installation_whose_env_lost_the_acceptance_says_so_instead_of_that_compose_cannot_read_it()
    {
        _docker.Images["ghcr.io/queuey-ai/server:1.2.0"] = TermsPackage("1.2.0");
        Assert.Equal(ExitCodes.Success, (await Run("server", "init", "--version", "1.2.0", "--dir", _dir, "--accept-terms", Terms)).Exit);
        string envFile = Path.Combine(_dir, ".env");
        File.WriteAllLines(envFile, File.ReadAllLines(envFile).Where(l => !l.StartsWith("QUEUEY_ACCEPT_TERMS=", StringComparison.Ordinal)));

        var stop = await Run("server", "stop", "--dir", _dir);
        var status = await Run("server", "status", "--dir", _dir);

        foreach (var run in new[] { stop, status })
        {
            Assert.Equal(ExitCodes.Configuration, run.Exit);
            Assert.Contains("has not accepted the Queuey Self-Hosted License Terms, version selfhost-1.0, which its package requires", run.Stderr);
            Assert.Contains("QUEUEY_ACCEPT_TERMS=selfhost-1.0", run.Stderr);
        }
    }

    [Fact]
    public async Task A_migrate_plan_that_refuses_with_exit_code_5_says_the_terms_are_not_accepted()
    {
        _docker.Images["ghcr.io/queuey-ai/server:1.2.0"] = TermsPackage("1.2.0");
        _docker.Images["ghcr.io/queuey-ai/server:1.3.0"] = TermsPackage("1.3.0");
        Assert.Equal(ExitCodes.Success, (await Run("server", "init", "--version", "1.2.0", "--dir", _dir, "--accept-terms", Terms)).Exit);
        _docker.ExitWith["compose run --rm migrate migrate plan"] = 5;

        var run = await Upgrade("--version", "1.3.0");

        Assert.Equal(ExitCodes.Configuration, run.Exit);
        Assert.EndsWith(
            "Config error: Queuey 1.3.0 is in place, but Queuey Self-Hosted License Terms (selfhost-1.0) have not been accepted for this installation, " +
            $"so it was not started and the databases were not migrated. The backup is in {Path.Combine(_dir, "backups")}.\n" +
            "  → Read the terms at https://queuey.ai/legal/self-hosted, then set QUEUEY_ACCEPT_TERMS=selfhost-1.0 in .env and run queuey server start.",
            run.Stderr.Replace("\r\n", "\n").TrimEnd());
        Assert.DoesNotContain("compose up -d", _docker.Calls);
    }

    // Pakken sier ./backups, men en override kan flytte backupen; meldingen viser der Compose monterte den da backupen ble tatt.
    [Fact]
    public async Task A_migrate_plan_refusal_names_where_compose_put_the_backup_when_an_override_moved_it()
    {
        _docker.Images["ghcr.io/queuey-ai/server:1.2.0"] = TermsPackage("1.2.0");
        _docker.Images["ghcr.io/queuey-ai/server:1.3.0"] = TermsPackage("1.3.0");
        Assert.Equal(ExitCodes.Success, (await Run("server", "init", "--version", "1.2.0", "--dir", _dir, "--accept-terms", Terms)).Exit);
        _docker.Config = """{"name":"queuey-x","services":{"backup":{"volumes":[{"type":"bind","source":"/srv/queuey-backups","target":"/backups"}]}}}""";
        _docker.ExitWith["compose run --rm migrate migrate plan"] = 5;

        var run = await Upgrade("--version", "1.3.0");

        Assert.Equal(ExitCodes.Configuration, run.Exit);
        Assert.Contains("The backup is in /srv/queuey-backups.", run.Stderr);
        int config = _docker.Calls.IndexOf("compose config --format json backup");
        Assert.True(config >= 0 && config < _docker.Calls.IndexOf("compose run --rm backup"), string.Join(" | ", _docker.Calls));
    }

    // ── lisensen viser aksepten ─────────────────────────────────────────

    [Fact]
    public async Task The_license_shows_the_accepted_terms_above_the_activation_code_as_the_server_does()
    {
        await RunningInstallation();
        _docker.License = new DockerResult(0, """
            {"edition":"free","plan":"Free","state":"free","receivedLimit":5000,"receivedLastDays":12,"volumeWindowDays":30,
             "version":"1.2.0","activationCode":"QY1.abc","termsVersion":"selfhost-1.0","termsAcceptedAt":"2026-12-07T09:15:30+00:00"}
            """, "");

        var run = await Run("server", "status", "--dir", _dir);

        Assert.Equal(ExitCodes.Success, run.Exit);
        string[] lines = run.Stdout.TrimEnd().Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        Assert.Equal(new[]
        {
            "  Queuey Self-Hosted License Terms selfhost-1.0, accepted 2026-12-07 09:15 UTC",
            "  Activation code: QY1.abc",
        }, lines[^2..]);
    }

    [Fact]
    public async Task The_license_shows_no_terms_line_when_the_server_has_recorded_no_acceptance()
    {
        await RunningInstallation();
        _docker.License = new DockerResult(0, FrozenFree, "");

        var run = await Run("server", "status", "--dir", _dir);

        Assert.Equal(ExitCodes.Success, run.Exit);
        Assert.DoesNotContain("License Terms", run.Stdout);
    }
}
