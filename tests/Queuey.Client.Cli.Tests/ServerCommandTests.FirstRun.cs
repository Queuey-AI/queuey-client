using System.Text.Json;
using Queuey.Client.Cli;
using Queuey.Server.Hosting;

namespace Queuey.Client.Cli.Tests;

/// <summary>
/// Første start (2026-12-05): e-posten og passordet spørres om i en terminal og aldri ellers, et valgt passord står
/// aldri på disk, nøkkelen lages ved første start og gjenbrukes uten passord, `server key` gir den bare når det bes om, profilen
/// local skrives for standardmappen, og sluttteksten sier hvordan konsollet, CLI-en og MCP brukes.
/// </summary>
public sealed partial class ServerCommandTests
{
    private const string Owner = """{"licenses":[{"licensePublicId":"lic_mine","role":"Owner","accessSource":"direct"}]}""";
    private const string WithTestQueue = """[{"publicId":"ten_1","queues":[{"publicId":"que_1","name":"server-test","archivedAtUtc":null}]}]""";

    /// <summary>Svarer i rekkefølge, som en person ved tastaturet.</summary>
    private static Func<CancellationToken, string?> Typed(params string[] answers)
    {
        var queue = new Queue<string>(answers);
        return _ => queue.Count > 0 ? queue.Dequeue() : throw new InvalidOperationException("Asked once more than the test answers.");
    }

    private void AtATerminal(params string[] passwords)
    {
        ServerCommand.IsTerminal = () => true;
        ServerCommand.ReadSecret = Typed(passwords);
    }

    private string Developer() => File.ReadAllText(Path.Combine(_dir, "developer.json"));

    // ── init: e-posten ──────────────────────────────────────────────────

    [Fact]
    public async Task Init_at_a_terminal_asks_for_the_email_and_asks_again_after_one_that_is_not_an_address()
    {
        ServerCommand.IsTerminal = () => true;
        var answers = new Queue<string>(new[] { "not-an-address", "me@example.test" });
        ServerCommand.ReadLine = () => answers.Dequeue();

        var run = await Run("server", "init", "--version", "1.0.0", "--dir", _dir, "--accept-terms", "selfhost-1.0");

        Assert.Equal(ExitCodes.Success, run.Exit);
        Assert.Empty(answers);
        Assert.Contains("That is not an email address", run.Stdout);
        Assert.Equal("me@example.test", new ServerFolder(_dir).State!.DeveloperEmail);
    }

    [Fact]
    public async Task Init_at_a_terminal_takes_the_default_email_on_enter()
    {
        ServerCommand.IsTerminal = () => true;
        ServerCommand.ReadLine = () => "";

        var run = await Run("server", "init", "--version", "1.0.0", "--dir", _dir, "--accept-terms", "selfhost-1.0");

        Assert.Equal(ExitCodes.Success, run.Exit);
        Assert.Equal(LocalDeveloper.DefaultEmail, new ServerFolder(_dir).State!.DeveloperEmail);
    }

    [Fact]
    public async Task Init_asks_nothing_when_the_email_is_given_or_nobody_is_at_a_terminal()
    {
        ServerCommand.ReadLine = () => throw new InvalidOperationException("init asked");

        var unattended = await Run("server", "init", "--version", "1.0.0", "--dir", _dir, "--accept-terms", "selfhost-1.0");
        ServerCommand.IsTerminal = () => true;
        string other = Path.Combine(_root, "other");
        var given = await Run("server", "init", "--version", "1.0.0", "--dir", other, "--email", "given@example.test", "--accept-terms", "selfhost-1.0");

        Assert.Equal(ExitCodes.Success, unattended.Exit);
        Assert.Equal(LocalDeveloper.DefaultEmail, new ServerFolder(_dir).State!.DeveloperEmail);
        Assert.Equal(ExitCodes.Success, given.Exit);
        Assert.Equal("given@example.test", new ServerFolder(other).State!.DeveloperEmail);
    }

    // ── første start: passordet ─────────────────────────────────────────

    [Fact]
    public async Task A_password_chosen_at_the_first_start_signs_in_and_is_never_written_down()
    {
        await Init();
        AtATerminal("Chosen-pass-1", "Chosen-pass-1");
        var api = new FakeQueuey(Owner, WithTestQueue);

        var run = await Start(api);

        Assert.Equal(ExitCodes.Success, run.Exit);
        Assert.Equal("Chosen-pass-1", api.Password);
        string file = Developer();
        Assert.DoesNotContain("Chosen-pass-1", file);
        Assert.DoesNotContain("password", file);
        Assert.Contains("\"subject\": \"kc-user-1\"", file);
        Assert.DoesNotContain(Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories), f => File.ReadAllText(f).Contains("Chosen-pass-1"));
        Assert.DoesNotContain("Chosen-pass-1", run.Stdout + run.Stderr);
        Assert.Contains("with the password you chose; it is not kept anywhere", run.Stdout);
        Assert.Contains("Choose a password for developer@queuey.localhost to sign in to the console. It is kept nowhere, so remember it. " +
                        $"Enter for a generated one, kept in developer.json in {_dir}: ", run.Stdout);
        Assert.Contains("Type it again: ", run.Stdout);
        Assert.DoesNotContain("Sign in to the console at", run.Stdout);
        // Passordet i minnet lagde nøkkelen, og testleveringen kjørte med den.
        Assert.Contains("went in through the ingress", run.Stdout);
        Assert.All(api.SignIns, password => Assert.Equal("Chosen-pass-1", password));
    }

    [Fact]
    public async Task Enter_at_the_password_question_gives_a_generated_password_that_is_kept()
    {
        await Init();
        AtATerminal("");
        var api = new FakeQueuey(Owner, WithTestQueue);

        var run = await Start(api);

        Assert.Equal(ExitCodes.Success, run.Exit);
        using var developer = JsonDocument.Parse(Developer());
        Assert.Equal(api.Password, developer.RootElement.GetProperty("password").GetString());
        Assert.Equal(32, api.Password!.Length);
        Assert.Contains("the password is in", run.Stdout);
    }

    [Fact]
    public async Task A_password_keycloak_refuses_shows_why_and_is_asked_for_again()
    {
        await Init();
        AtATerminal("short", "short", "Long-enough-2", "Long-enough-2");
        var api = new FakeQueuey(Owner, WithTestQueue);
        api.RefusedPasswords.Add("short");

        var run = await Start(api);

        Assert.Equal(ExitCodes.Success, run.Exit);
        Assert.Contains("Keycloak refused the password: Password policy not met. Choose another.", run.Stdout);
        Assert.Equal("Long-enough-2", api.Password);
        Assert.DoesNotContain("password", Developer());
    }

    [Fact]
    public async Task Two_passwords_that_differ_are_asked_for_again()
    {
        await Init();
        AtATerminal("First-pass-1", "Other-pass-1", "First-pass-1", "First-pass-1");
        var api = new FakeQueuey(Owner, WithTestQueue);

        var run = await Start(api);

        Assert.Equal(ExitCodes.Success, run.Exit);
        Assert.Contains("The two did not match.", run.Stdout);
        Assert.Equal("First-pass-1", api.Password);
    }

    [Fact]
    public async Task Without_a_terminal_the_first_start_asks_nothing_and_keeps_a_generated_password()
    {
        await Init();
        var api = new FakeQueuey(Owner, WithTestQueue);

        var run = await Start(api);

        Assert.Equal(ExitCodes.Success, run.Exit);
        using var developer = JsonDocument.Parse(Developer());
        Assert.Equal(api.Password, developer.RootElement.GetProperty("password").GetString());
    }

    // ── nøkkelen ────────────────────────────────────────────────────────

    [Fact]
    public async Task The_first_start_makes_the_key_and_a_later_start_reuses_it_without_signing_in_to_make_one()
    {
        await Init();
        var first = new FakeQueuey(Owner, WithTestQueue);
        var made = await Start(first, null, "--no-test");
        var later = new FakeQueuey(Owner, WithTestQueue);

        var again = await Start(later, null, "--no-test");

        Assert.Equal(ExitCodes.Success, made.Exit);
        Assert.Equal(1, first.Minted);
        Assert.Contains(MintedKey, File.ReadAllText(Path.Combine(_dir, "app-key.json")));
        Assert.Equal(ExitCodes.Success, again.Exit);
        Assert.Equal(0, later.Minted);
        Assert.Empty(later.SignIns);
        // Nøkkelen prøves i sitt eget arbeidsområde: GET /tenants spør om hele lisensen, og der får den 403.
        RecordedRequest check = Assert.Single(later.Handler.Requests, r => r.Key == "GET /tenants/ten_1/queues");
        Assert.Equal(MintedKey, later.HeaderOf(check, "X-Api-Key"));
        Assert.Null(later.LicenseOf(check));
        Assert.Null(later.HeaderOf(check, "Authorization"));
        Assert.DoesNotContain(later.Handler.Requests, r => r.Key == "GET /tenants");
        Assert.DoesNotContain("qak_minted", made.Stdout + made.Stderr + again.Stdout + again.Stderr);
    }

    // Avgjort 2026-12-05: testleveringen bruker nøkkelen, og API-et gir den ikke retten til å lese eventer. Mottakeren som fikk
    // eventet med noncen, er beviset, så statusen leses ikke.
    [Fact]
    public async Task The_test_delivery_runs_with_the_key_alone_and_never_reads_the_event_back()
    {
        await Init();
        WriteDeveloper();
        WriteKey();
        var api = new FakeQueuey(Owner, WithTestQueue);

        var run = await Start(api);

        Assert.Equal(ExitCodes.Success, run.Exit);
        Assert.Empty(api.SignIns);
        Assert.Equal(new[] { "mode 3", "address", "event", "mode 1" }, api.Steps);
        var delivery = api.Handler.Requests.Where(r => r.Path.StartsWith("/queues", StringComparison.Ordinal) || r.Path.EndsWith("/queues", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(delivery);
        Assert.All(delivery, r =>
        {
            Assert.Equal(KeptKey, api.HeaderOf(r, "X-Api-Key"));
            Assert.Null(api.HeaderOf(r, "Authorization"));
            Assert.Null(api.LicenseOf(r));
        });
        Assert.Contains("evt_test went in through the ingress and reached a receiver on this machine", run.Stdout);
        Assert.DoesNotContain("status", run.Stdout);
    }

    [Fact]
    public async Task With_a_chosen_password_a_later_start_runs_the_test_delivery_with_the_kept_key()
    {
        await Init();
        File.WriteAllText(Path.Combine(_dir, "developer.json"), """{"email":"developer@queuey.localhost","subject":"sub-1"}""");
        WriteKey();
        var api = new FakeQueuey(Owner, WithTestQueue);

        var run = await Start(api);

        Assert.Equal(ExitCodes.Success, run.Exit);
        Assert.Empty(api.SignIns);
        Assert.Equal(new[] { "mode 3", "address", "event", "mode 1" }, api.Steps);
        Assert.Contains("went in through the ingress", run.Stdout);
        Assert.DoesNotContain("skipped", run.Stdout);
        Assert.Contains("with the password you chose", run.Stdout);
    }

    [Fact]
    public async Task A_refused_key_is_replaced_by_signing_in_with_the_kept_password()
    {
        await Init();
        WriteDeveloper();
        WriteKey();
        var api = new FakeQueuey(Owner, WithTestQueue) { RejectsKey = true };

        var run = await Start(api, null, "--no-test");

        Assert.True(run.Exit == ExitCodes.Success, run.Stderr);
        Assert.Equal(1, api.Minted);
        Assert.Equal(new[] { "pw" }, api.SignIns);
        Assert.Contains(MintedKey, File.ReadAllText(Path.Combine(_dir, "app-key.json")));
    }

    [Fact]
    public async Task A_refused_key_and_a_chosen_password_without_a_terminal_fail_and_say_what_to_do()
    {
        await Init();
        File.WriteAllText(Path.Combine(_dir, "developer.json"), """{"email":"developer@queuey.localhost","subject":"sub-1"}""");
        WriteKey();
        var api = new FakeQueuey(Owner, WithTestQueue) { RejectsKey = true };

        var run = await Start(api, null, "--no-test");

        Assert.Equal(ExitCodes.Configuration, run.Exit);
        Assert.Contains("no longer works", run.Stderr);
        Assert.Contains("queuey login --api-base http://127.0.0.1:8080", run.Stderr);
        Assert.Contains("make a key in the console (http://127.0.0.1:3000)", run.Stderr);
        Assert.Empty(api.SignIns);
        Assert.Equal(0, api.Minted);
    }

    [Fact]
    public async Task A_refused_key_and_a_chosen_password_at_a_terminal_ask_for_the_password_again_until_it_signs_in()
    {
        await Init();
        File.WriteAllText(Path.Combine(_dir, "developer.json"), """{"email":"developer@queuey.localhost","subject":"sub-1"}""");
        WriteKey();
        AtATerminal("wrong", "Chosen-pass-1");
        var api = new FakeQueuey(Owner, WithTestQueue) { RejectsKey = true, Password = "Chosen-pass-1" };

        var run = await Start(api, null, "--no-test");

        Assert.Equal(ExitCodes.Success, run.Exit);
        Assert.Equal(new[] { "wrong", "Chosen-pass-1" }, api.SignIns);
        Assert.Contains("did not sign developer@queuey.localhost in with that password", run.Stdout);
        Assert.Equal(1, api.Minted);
        Assert.DoesNotContain("Chosen-pass-1", Developer() + File.ReadAllText(Path.Combine(_dir, "app-key.json")));
    }

    // 2026-12-05: 403 betyr at nøkkelen er kjent og innskrenket i konsollet. Den beholdes, og ingen ny lages.
    [Fact]
    public async Task A_key_someone_narrowed_is_kept_the_test_is_skipped_and_start_succeeds()
    {
        await Init();
        WriteDeveloper();
        WriteKey();
        ServerCommand.DefaultFolder = () => _dir;
        string home = Path.Combine(_root, "home");
        Directory.CreateDirectory(home);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(home, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        string profiles = """{"profiles":{"local":{"apiKey":"KEPT","license":"lic_mine","tenant":"ten_1","apiBase":"http://127.0.0.1:8080","ingressBase":"http://127.0.0.1:8081"}}}""".Replace("KEPT", KeptKey);
        string config = UserProfilesTests.WriteUserConfig(home, profiles);
        string keyFile = Path.Combine(_dir, "app-key.json");
        string before = File.ReadAllText(keyFile);
        var api = new FakeQueuey(Owner, WithTestQueue) { NarrowsKey = true };

        var run = await Start(api, new Dictionary<string, string> { ["QUEUEY_USER_CONFIG"] = config });

        Assert.Equal(ExitCodes.Success, run.Exit);
        Assert.Equal(0, api.Minted);
        Assert.Empty(api.SignIns);
        Assert.Empty(api.Steps);
        Assert.Equal(before, File.ReadAllText(keyFile));
        Assert.Equal(profiles, File.ReadAllText(config));
        Assert.Contains("CLI: the profile local was not touched: the installation's key may no longer read the workspace's queues.", run.Stdout);
        Assert.Contains("Test delivery skipped: the installation's key may no longer read the workspace's queues, so start keeps it as it is " +
                        $"and does not run the test. Delete {keyFile} for a new key at the next start; the old one works until it is " +
                        "revoked in the console (http://127.0.0.1:3000). To keep this key instead, give it its rights back through the API: " +
                        "the console does not change a key's rights.", run.Stdout);
    }

    [Fact]
    public async Task A_frozen_installation_makes_no_key_writes_no_profile_and_start_succeeds()
    {
        await Init();
        WriteDeveloper();
        ServerCommand.DefaultFolder = () => _dir;
        string config = Path.Combine(_root, "home", "config.json");
        var api = new FakeQueuey(Owner, WithTestQueue) { RefusesChangesWith = "installation_frozen", KeyRefusedWith = "installation_frozen" };

        var run = await Start(api, new Dictionary<string, string> { ["QUEUEY_USER_CONFIG"] = config });

        Assert.Equal(ExitCodes.Success, run.Exit);
        Assert.False(File.Exists(Path.Combine(_dir, "app-key.json")));
        Assert.False(File.Exists(config));
        Assert.Contains("CLI: the profile local was not written: the installation is frozen, so it has no key to put in it.", run.Stdout);
        Assert.Contains("Test delivery skipped: the installation is frozen, so it cannot make the key the test runs with. " +
                        "What runs keeps running; `queuey server license` says why it is frozen.", run.Stdout);
        Assert.DoesNotContain("Test delivery …", run.Stdout);
        Assert.Empty(api.Steps);
        Assert.DoesNotContain("App:", run.Stdout);
        // Uten nøkkel lover MCP-linjen ingen.
        Assert.Contains("  It takes the installation's key, and the installation has none yet.", run.Stdout);
        Assert.DoesNotContain("X-Api-Key", run.Stdout);
    }

    // ── server key ──────────────────────────────────────────────────────

    [Fact]
    public async Task Server_key_without_write_or_show_secret_prints_no_secret()
    {
        await Init();
        WriteKey();

        var text = await Run("server", "key", "--dir", _dir);
        var json = await Run("server", "key", "--dir", _dir, "--json");

        Assert.Equal(ExitCodes.Success, text.Exit);
        Assert.Contains("it is not shown", text.Stdout);
        Assert.Contains("queuey server key --write .env", text.Stdout);
        Assert.Equal(ExitCodes.Success, json.Exit);
        using var answer = JsonDocument.Parse(json.Stdout);
        Assert.False(answer.RootElement.GetProperty("shown").GetBoolean());
        Assert.Equal("ten_1", answer.RootElement.GetProperty("tenant").GetString());
        Assert.False(answer.RootElement.TryGetProperty("apiKey", out _));
        Assert.DoesNotContain("s3cret", text.Stdout + text.Stderr + json.Stdout + json.Stderr);
    }

    [Fact]
    public async Task Server_key_show_secret_prints_the_key_and_warns()
    {
        await Init();
        WriteKey();

        var text = await Run("server", "key", "--dir", _dir, "--show-secret");
        var json = await Run("server", "key", "--dir", _dir, "--show-secret", "--json");

        Assert.Equal(ExitCodes.Success, text.Exit);
        Assert.Contains($"QUEUEY_API_KEY = {KeptKey}", text.Stdout);
        Assert.Contains("QUEUEY_API_BASE = http://127.0.0.1:8080", text.Stdout);
        Assert.Contains("--show-secret prints the key", text.Stderr);
        using var answer = JsonDocument.Parse(json.Stdout);
        Assert.Equal(KeptKey, answer.RootElement.GetProperty("apiKey").GetString());
        Assert.Equal("lic_mine", answer.RootElement.GetProperty("license").GetString());
    }

    [Fact]
    public async Task Server_key_write_puts_the_key_in_a_private_file_and_not_in_the_output()
    {
        await Init();
        WriteKey();
        string target = Path.Combine(_root, "app.env");

        var run = await Run("server", "key", "--dir", _dir, "--write", target, "--json");

        Assert.Equal(ExitCodes.Success, run.Exit);
        var written = ServerFolder.ReadEnv(target);
        Assert.Equal(KeptKey, written["QUEUEY_API_KEY"]);
        Assert.Equal("ten_1", written["QUEUEY_TENANT"]);
        Assert.Equal("http://127.0.0.1:8081", written["QUEUEY_INGRESS_BASE"]);
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(target));
        Assert.DoesNotContain("s3cret", run.Stdout + run.Stderr);
        using var answer = JsonDocument.Parse(run.Stdout);
        Assert.Equal("file", answer.RootElement.GetProperty("target").GetString());
    }

    [Fact]
    public async Task Server_key_write_to_a_place_that_cannot_take_it_says_nothing_was_written()
    {
        await Init();
        WriteKey();

        var run = await Run("server", "key", "--dir", _dir, "--write", _root);

        Assert.Equal(ExitCodes.Usage, run.Exit);
        Assert.Contains("which is a folder. Nothing was written.", run.Stderr);
        Assert.DoesNotContain("minted", run.Stderr);
    }

    [Fact]
    public async Task Server_key_write_over_another_key_says_so_with_the_old_one_masked()
    {
        await Init();
        WriteKey();
        string target = Path.Combine(_root, "app.env");
        File.WriteAllText(target, $"QUEUEY_API_KEY={OtherKey}\n");

        var run = await Run("server", "key", "--dir", _dir, "--write", target);

        Assert.Equal(ExitCodes.Success, run.Exit);
        Assert.Contains("held another QUEUEY_API_KEY (", run.Stderr);
        Assert.Contains("revoke it in the Queuey console if nothing needs it", run.Stderr);
        Assert.DoesNotContain(OtherKey, run.Stdout + run.Stderr);
        Assert.Equal(KeptKey, ServerFolder.ReadEnv(target)["QUEUEY_API_KEY"]);
    }

    [Fact]
    public async Task Server_key_before_the_first_start_says_start_makes_it()
    {
        await Init();

        var run = await Run("server", "key", "--dir", _dir);

        Assert.Equal(ExitCodes.Configuration, run.Exit);
        Assert.Contains("has no key yet", run.Stderr);
        Assert.Contains("queuey server start", run.Stderr);
    }

    // ── profilen local ──────────────────────────────────────────────────

    [Fact]
    public async Task Start_writes_the_profile_local_for_the_installation_in_the_default_folder()
    {
        await Init();
        WriteDeveloper();
        ServerCommand.DefaultFolder = () => _dir;
        string home = Path.Combine(_root, "home");
        Directory.CreateDirectory(home);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(home, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        string config = UserProfilesTests.WriteUserConfig(home, """{"profiles":{"prod":{"apiKey":"PROD","license":"lic_p"}}}""".Replace("PROD", ProdKey));
        var env = new Dictionary<string, string> { ["QUEUEY_USER_CONFIG"] = config };
        var api = new FakeQueuey(Owner, WithTestQueue);

        var run = await Start(api, env, "--no-test");

        Assert.Equal(ExitCodes.Success, run.Exit);
        ConnectionProfile local = UserProfiles.Load("local", name => env.GetValueOrDefault(name), out _);
        Assert.Equal(MintedKey, local.ApiKey);
        Assert.Equal("lic_mine", local.License);
        Assert.Equal("ten_1", local.Tenant);
        Assert.Equal("http://127.0.0.1:8080", local.ApiBase);
        Assert.Equal("http://127.0.0.1:8081", local.IngressBase);
        Assert.Equal(ProdKey, UserProfiles.Load("prod", name => env.GetValueOrDefault(name), out _).ApiKey);
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(config));
        Assert.Contains($"CLI: `queuey --profile local …` works now, with the installation's key (in {config}).", run.Stdout);
        // Ordlyden festes her; Usage, README-ene og CHANGELOG sier det samme.
        Assert.Contains("App: `queuey server key --write .env` gives an app the installation's key. It publishes events, changes the " +
                        "workspace's queues, including where they deliver, can listen to them, and manages the workspace's streams, " +
                        "packages and integrations. It cannot list or search stored events; commands that do, need `queuey login`.", run.Stdout);
        Assert.DoesNotContain("s3cret", run.Stdout + run.Stderr);

        // Profilen er klar: whoami leser den uten å koble til.
        var whoami = await CliHarness.RunAsync(() => CliEntry.RunAsync(new[] { "whoami", "--profile", "local", "--json" }), env: env);
        Assert.Equal(ExitCodes.Success, whoami.Exit);
        Assert.Contains("ten_1", whoami.Stdout);
    }

    // 2026-12-05: med innloggingstjenesten på skal `queuey --profile local …` gi full tilgang som personen
    // selv etter én godkjenning, og en nøkkel i profilen ville vunnet over innloggingen.
    [Fact]
    public async Task With_the_sign_in_service_on_the_profile_local_has_no_key_and_the_text_says_to_log_in_to_it()
    {
        await Init();
        WriteDeveloper();
        ServerCommand.DefaultFolder = () => _dir;
        string config = Path.Combine(_root, "home", "config.json");
        var env = new Dictionary<string, string> { ["QUEUEY_USER_CONFIG"] = config };
        var api = new FakeQueuey(Owner, WithTestQueue) { SignIn = true };

        var run = await Start(api, env, "--no-test");

        Assert.Equal(ExitCodes.Success, run.Exit);
        ConnectionProfile local = UserProfiles.Load("local", name => env.GetValueOrDefault(name), out _);
        Assert.Null(local.ApiKey);
        Assert.Equal("lic_mine", local.License);
        Assert.Equal("ten_1", local.Tenant);
        Assert.Equal("http://127.0.0.1:8080", local.ApiBase);
        Assert.Equal("http://127.0.0.1:8081", local.IngressBase);
        Assert.DoesNotContain("qak_", File.ReadAllText(config));
        Assert.Contains("CLI: run `queuey login --profile local` and approve it once in the browser. Then `queuey --profile local …` works as you.", run.Stdout);
        Assert.Contains("App: `queuey server key --write .env` gives an app the installation's key. " + AppKey.WhatItMay, run.Stdout);
        // Hva nøkkelen kan, står én gang.
        Assert.Single(run.Stdout.Split('\n'), line => line.Contains("cannot list or search stored events", StringComparison.Ordinal));
    }

    [Fact]
    public async Task With_the_sign_in_service_on_a_key_already_in_the_profile_local_stays_and_the_text_says_how_to_remove_it()
    {
        await Init();
        WriteDeveloper();
        ServerCommand.DefaultFolder = () => _dir;
        string home = Path.Combine(_root, "home");
        Directory.CreateDirectory(home);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(home, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        string before = """{"profiles":{"local":{"apiKey":"OLD","license":"lic_mine","tenant":"ten_1","apiBase":"http://127.0.0.1:8080"}}}""".Replace("OLD", OldKey);
        string config = UserProfilesTests.WriteUserConfig(home, before);
        var api = new FakeQueuey(Owner, WithTestQueue) { SignIn = true };

        var run = await Start(api, new Dictionary<string, string> { ["QUEUEY_USER_CONFIG"] = config }, "--no-test");

        Assert.Equal(ExitCodes.Success, run.Exit);
        Assert.Equal(before, File.ReadAllText(config));
        Assert.Contains($"CLI: the profile local in {config} has an apiKey, which wins over a login. To work as yourself, remove " +
                        "\"apiKey\" from it, then run `queuey login --profile local`.", run.Stdout);
        Assert.DoesNotContain(OldKey, run.Stdout + run.Stderr);
    }

    // 2026-12-05: en nøkkel personen selv har lagt i profilen local, byttes ikke ut. Installasjonens forrige
    // nøkkel gjør det.
    [Fact]
    public async Task A_key_of_the_persons_own_in_the_profile_local_stays_and_the_text_says_so()
    {
        await Init();
        WriteDeveloper();
        ServerCommand.DefaultFolder = () => _dir;
        string home = Path.Combine(_root, "home");
        Directory.CreateDirectory(home);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(home, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        string mine = """{"profiles":{"local":{"apiKey":"MINE","license":"lic_mine","tenant":"ten_1","apiBase":"http://127.0.0.1:8080"}}}""".Replace("MINE", MineKey);
        string config = UserProfilesTests.WriteUserConfig(home, mine);
        var api = new FakeQueuey(Owner, WithTestQueue);

        var run = await Start(api, new Dictionary<string, string> { ["QUEUEY_USER_CONFIG"] = config }, "--no-test");

        Assert.Equal(ExitCodes.Success, run.Exit);
        Assert.Equal(mine, File.ReadAllText(config));
        Assert.Contains($"CLI: the profile local in {config} has another API key than the installation's, so it was left as it is. " +
                        "To use the installation's key there, remove \"apiKey\" from it, and the next start writes it.", run.Stdout);
    }

    // 2026-12-05: en profil local uten nøkkel som brukes med en innlogging, får ikke nøkkelen stille. Nøkkelen ville vunnet
    // over innloggingen, også når innloggingstjenesten bare ikke svarte ved denne starten.
    [Fact]
    public async Task A_profile_local_without_a_key_gets_none_while_this_machine_has_a_login_for_the_installation()
    {
        await Init();
        WriteDeveloper();
        ServerCommand.DefaultFolder = () => _dir;
        string home = PrivateHome();
        const string before = """{"profiles":{"local":{"license":"lic_mine","tenant":"ten_1","apiBase":"http://127.0.0.1:8080"}}}""";
        string config = UserProfilesTests.WriteUserConfig(home, before);
        StoreLogin(config, "http://127.0.0.1:8080");
        var api = new FakeQueuey(Owner, WithTestQueue);

        var run = await Start(api, new Dictionary<string, string> { ["QUEUEY_USER_CONFIG"] = config }, "--no-test");

        Assert.Equal(ExitCodes.Success, run.Exit);
        Assert.Equal(before, File.ReadAllText(config));
        Assert.Contains($"CLI: the profile local in {config} has no API key, and this machine has a login for http://127.0.0.1:8080, so the " +
                        "installation's key was not put in it: a key there would win over the login. To use the key there anyway, add it as " +
                        "\"apiKey\"; `queuey server key --show-secret` shows it.", run.Stdout);
    }

    [Fact]
    public async Task A_new_profile_local_gets_the_key_even_with_a_login_for_the_installation()
    {
        await Init();
        WriteDeveloper();
        ServerCommand.DefaultFolder = () => _dir;
        string home = PrivateHome();
        string config = UserProfilesTests.WriteUserConfig(home, """{"profiles":{}}""");
        StoreLogin(config, "http://127.0.0.1:8080");
        var env = new Dictionary<string, string> { ["QUEUEY_USER_CONFIG"] = config };
        var api = new FakeQueuey(Owner, WithTestQueue);

        var run = await Start(api, env, "--no-test");

        Assert.Equal(ExitCodes.Success, run.Exit);
        Assert.Equal(MintedKey, UserProfiles.Load("local", name => env.GetValueOrDefault(name), out _).ApiKey);
        Assert.Contains($"CLI: `queuey --profile local …` works now, with the installation's key (in {config}).", run.Stdout);
    }

    // 2026-12-05: en nøkkel noen har innskrenket i konsollet, skrives ikke til profilen local; linjen sier hva personen gjør.
    [Fact]
    public async Task A_key_someone_narrowed_is_not_written_to_the_profile_local()
    {
        await Init();
        WriteDeveloper();
        WriteKey();
        ServerCommand.DefaultFolder = () => _dir;
        string config = Path.Combine(_root, "home", "config.json");
        var api = new FakeQueuey(Owner, WithTestQueue) { NarrowsKey = true };

        var run = await Start(api, new Dictionary<string, string> { ["QUEUEY_USER_CONFIG"] = config }, "--no-test");

        Assert.Equal(ExitCodes.Success, run.Exit);
        Assert.False(File.Exists(config));
        Assert.Contains("CLI: the profile local was not touched: the installation's key may no longer read the workspace's queues. " +
                        $"Delete {Path.Combine(_dir, "app-key.json")} for a new key at the next start; the old one works until it is revoked " +
                        "in the console (http://127.0.0.1:3000). To keep this key instead, give it its rights back through the API: the " +
                        "console does not change a key's rights.", run.Stdout);
        Assert.DoesNotContain("works now, with the installation's key", run.Stdout);
    }

    private string PrivateHome()
    {
        string home = Path.Combine(_root, "home");
        Directory.CreateDirectory(home);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(home, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return home;
    }

    // En innlogging slik `queuey login` lagrer den, i credentials.json ved siden av config.json.
    private static void StoreLogin(string config, string apiBase)
        => LoginStore.Write(Path.Combine(Path.GetDirectoryName(config)!, LoginStore.FileName), new CredentialsFile
        {
            Logins = { new StoredLogin { ApiBase = apiBase, License = "lic_mine", Scope = "operate", AccessToken = "token" } },
        });

    [Fact]
    public async Task The_installations_previous_key_in_the_profile_local_is_replaced_with_the_new_one()
    {
        await Init();
        WriteDeveloper();
        WriteKey();
        ServerCommand.DefaultFolder = () => _dir;
        string home = Path.Combine(_root, "home");
        Directory.CreateDirectory(home);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(home, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        string config = UserProfilesTests.WriteUserConfig(home,
            """{"profiles":{"local":{"apiKey":"KEPT","license":"lic_mine","tenant":"ten_1","apiBase":"http://127.0.0.1:8080"}}}""".Replace("KEPT", KeptKey));
        var env = new Dictionary<string, string> { ["QUEUEY_USER_CONFIG"] = config };
        var api = new FakeQueuey(Owner, WithTestQueue) { RejectsKey = true };

        var run = await Start(api, env, "--no-test");

        Assert.Equal(ExitCodes.Success, run.Exit);
        Assert.Equal(MintedKey, UserProfiles.Load("local", name => env.GetValueOrDefault(name), out _).ApiKey);
        Assert.Contains("Note: The API refused the installation's key, so a new one was made. If the old key is still listed in the " +
                        "console (http://127.0.0.1:3000), revoke it there.", run.Stderr);
    }

    [Fact]
    public async Task A_profile_local_that_points_elsewhere_is_left_as_it_is_and_the_text_says_so()
    {
        await Init();
        WriteDeveloper();
        ServerCommand.DefaultFolder = () => _dir;
        string home = Path.Combine(_root, "home");
        Directory.CreateDirectory(home);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(home, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        string mine = """{"profiles":{"local":{"apiKey":"MINE","license":"lic_x","apiBase":"http://127.0.0.1:5084"}}}""".Replace("MINE", MineKey);
        string config = UserProfilesTests.WriteUserConfig(home, mine);
        var api = new FakeQueuey(Owner, WithTestQueue);

        var run = await Start(api, new Dictionary<string, string> { ["QUEUEY_USER_CONFIG"] = config }, "--no-test");

        Assert.Equal(ExitCodes.Success, run.Exit);
        Assert.Equal(mine, File.ReadAllText(config));
        Assert.Contains("the profile local in", run.Stdout);
        Assert.Contains("points to http://127.0.0.1:5084, so it was left as it is", run.Stdout);
    }

    [Fact]
    public async Task An_installation_outside_the_default_folder_gets_no_profile()
    {
        await Init();
        WriteDeveloper();
        string config = Path.Combine(_root, "home", "config.json");
        var api = new FakeQueuey(Owner, WithTestQueue);

        var run = await Start(api, new Dictionary<string, string> { ["QUEUEY_USER_CONFIG"] = config }, "--no-test");

        Assert.Equal(ExitCodes.Success, run.Exit);
        Assert.False(File.Exists(config));
        Assert.Contains("the profile local is only written for the installation in", run.Stdout);
    }

    // ── MCP ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task With_the_sign_in_service_on_the_mcp_line_has_no_key_and_names_queuey_login()
    {
        await Init();
        WriteDeveloper();
        var api = new FakeQueuey(Owner, WithTestQueue) { SignIn = true };

        var run = await Start(api, null, "--no-test");

        Assert.Equal(ExitCodes.Success, run.Exit);
        Assert.Contains("MCP (how AI clients connect to Queuey): http://127.0.0.1:8080/mcp", run.Stdout);
        Assert.Contains("claude mcp add --transport http queuey http://127.0.0.1:8080/mcp\n", run.Stdout.Replace("\r", ""));
        // Utenfor standardmappen er det ingen profil local, så CLI-en logges inn på adressen.
        Assert.Contains("`queuey login --api-base http://127.0.0.1:8080` signs the CLI in to this one.", run.Stdout);
        Assert.DoesNotContain("X-Api-Key", run.Stdout);
        Assert.DoesNotContain("s3cret", run.Stdout + run.Stderr);
    }

    [Fact]
    public async Task Without_the_sign_in_service_the_mcp_line_sends_the_key_from_server_key_and_never_the_key_itself()
    {
        await Init();
        WriteDeveloper();
        var api = new FakeQueuey(Owner, WithTestQueue);

        var run = await Start(api, null, "--no-test");

        Assert.Equal(ExitCodes.Success, run.Exit);
        Assert.Contains("claude mcp add --transport http queuey http://127.0.0.1:8080/mcp --header 'X-Api-Key: ${QUEUEY_API_KEY}'", run.Stdout);
        Assert.Contains("  QUEUEY_API_KEY must hold the key where the client runs; `queuey server key --show-secret` shows it.", run.Stdout);
        // Ingen innlogging å peke på, bare setningen om hva nøkkelen kan.
        Assert.DoesNotContain("queuey login --", run.Stdout);
        Assert.Contains("App: `queuey server key --write .env` gives an app the installation's key", run.Stdout);
        Assert.DoesNotContain("s3cret", run.Stdout + run.Stderr);
        Assert.Contains("GET /.well-known/oauth-authorization-server", api.Handler.Requests.Select(r => r.Key));
    }

    [Fact]
    public async Task Status_names_the_mcp_address_and_who_signs_in()
    {
        await Init();
        File.WriteAllText(Path.Combine(_dir, "developer.json"), """{"email":"me@example.test","subject":"sub-1"}""");
        WriteKey();
        _docker.Ps = Ps(("server", "running", "healthy", 0), ("migrate", "exited", "", 0));

        var text = await Run("server", "status", "--dir", _dir);
        var json = await Run("server", "status", "--dir", _dir, "--json");

        Assert.Contains("MCP http://127.0.0.1:8080/mcp", text.Stdout);
        Assert.Contains("sign in as me@example.test, with the password you chose", text.Stdout);
        using var status = JsonDocument.Parse(json.Stdout);
        Assert.Equal("http://127.0.0.1:8080/mcp", status.RootElement.GetProperty("addresses").GetProperty("mcp").GetString());
        Assert.Equal("me@example.test", status.RootElement.GetProperty("developer").GetString());
    }
}
