using System.ComponentModel;
using System.Text.Json;
using Queuey.Client.Cli;
using Queuey.Server.Hosting;

namespace Queuey.Client.Cli.Tests;

/// <summary>
/// <c>queuey server</c> against a Docker that answers from the test. What is under test is what the CLI asks Docker to do,
/// and what it writes in the folder: the package comes out of the image for the version, the installation's own files
/// survive an upgrade, and the data is deleted only when that is asked for twice. The real run against Docker is in the
/// PR (selfhost 4.8): init, start with the test delivery, stop, upgrade, delete.
/// </summary>
[Collection(ConsoleCollection.Name)]
public sealed partial class ServerCommandTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "queuey-server-cli-tests", Guid.NewGuid().ToString("N"));
    private readonly string _dir;
    private readonly FakeDocker _docker = new();
    private readonly Dictionary<string, string> _environment = new(StringComparer.Ordinal);

    public ServerCommandTests()
    {
        // Prosessens miljø, som Compose arver: testene setter sitt eget, så skallet de kjøres fra, ikke teller.
        Installation.ProcessVariable = name => _environment.TryGetValue(name, out string? value) ? value : null;
        _dir = Path.Combine(_root, "server");
        _docker.Images["ghcr.io/queuey-ai/server:1.0.0"] = Package("1.0.0", "README.md", "docs/operations.md");
        _docker.Images["ghcr.io/queuey-ai/server:1.1.0"] = Package("1.1.0", "README.md", "docs/upgrade.md");
        ServerDocker.Runner = _docker.RunAsync;
        ServerCommand.IsTerminal = () => false;
        FolderLock.LocksDirectory = () => Path.Combine(_root, "locks");
        // Testmottakeren står på loopback her, også når testene kjører på Linux: der ville den ellers spurt Docker om
        // broens adresse, og kallene testene teller, ville vært ulike fra system til system.
        TestDelivery.IsLinux = () => false;
        // Profilen local skrives bare for standardmappen; testene som vil ha den, peker den hit.
        ServerCommand.DefaultFolder = () => Path.Combine(_root, "not-this-installation");
        ServerCommand.ReadSecret = _ => throw new InvalidOperationException("No password is asked for outside a terminal.");
    }

    public void Dispose()
    {
        ServerDocker.Runner = (_, _) => throw new InvalidOperationException("No docker outside a test.");
        Installation.ProcessVariable = Environment.GetEnvironmentVariable;
        ServerCommand.IsTerminal = () => !Console.IsInputRedirected && !Console.IsOutputRedirected;
        ServerCommand.ReadLine = Console.ReadLine;
        ServerCommand.ReadSecret = _ => throw new InvalidOperationException("No password outside a test.");
        ServerCommand.DefaultFolder = () => ServerFolder.Resolve(null, _ => null).Path;
        TestDelivery.IsLinux = OperatingSystem.IsLinux;
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    // ── init ────────────────────────────────────────────────────────────

    [Fact]
    public async Task Init_writes_the_package_from_the_versions_image_and_an_installation_for_this_machine()
    {
        var run = await Run("server", "init", "--version", "1.0.0", "--dir", _dir, "--console-port", "13000", "--accept-terms", "selfhost-1.0");

        Assert.Equal(ExitCodes.Success, run.Exit);
        Assert.Equal("name: queuey # 1.0.0", File.ReadAllText(Path.Combine(_dir, "compose.yaml")));
        Assert.True(File.Exists(Path.Combine(_dir, "docs", "operations.md")));

        var env = ServerFolder.ReadEnv(Path.Combine(_dir, ".env"));
        Assert.Equal("1.0.0", env["QUEUEY_VERSION"]);
        Assert.Equal("idp", env["COMPOSE_PROFILES"]);
        Assert.Equal("http://127.0.0.1:13000", env["QUEUEY_CONSOLE_URL"]);
        Assert.Equal(ServerFolder.ProjectNameFor(_dir), env["COMPOSE_PROJECT_NAME"]);
        Assert.NotEqual(ServerFolder.ProjectNameFor(_dir), ServerFolder.ProjectNameFor(_dir + "-2"));
        Assert.Equal("13000", env["QUEUEY_CONSOLE_PORT"]);
        Assert.Equal("http://127.0.0.1:8082/realms/queuey", env["QUEUEY_OIDC_ISSUER"]);

        string overrides = File.ReadAllText(Path.Combine(_dir, "compose.override.yaml"));
        Assert.Contains("Cors__AllowLoopbackHttp=true", overrides);
        Assert.Contains("127.0.0.1:${QUEUEY_CONSOLE_PORT:-3000}:3000", overrides);
        Assert.Contains("host.docker.internal:host-gateway", overrides);

        Assert.Equal(64, File.ReadAllText(Path.Combine(_dir, "oidc-client-secret")).Trim().Length);
        if (!OperatingSystem.IsWindows())
        {
            // Konsollet leser hemmeligheten som sin egen bruker i containeren, så filen er lesbar for alle (0644). Det er
            // mappen som holder andre brukere på maskinen ute: bare eieren kommer inn (0700).
            Assert.Equal(ServerFolder.ReadableInContainers, File.GetUnixFileMode(Path.Combine(_dir, "oidc-client-secret")));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(_dir));
        }

        Assert.Contains("create ghcr.io/queuey-ai/server:1.0.0", _docker.Calls);
        Assert.Contains(_docker.Calls, c => c.StartsWith("cp container-1:/app/package/. ", StringComparison.Ordinal));
        Assert.Contains("rm container-1", _docker.Calls);
        Assert.DoesNotContain(_docker.Calls, c => c.StartsWith("compose", StringComparison.Ordinal) && !c.StartsWith("compose version", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Init_refuses_a_folder_that_already_holds_an_installation_and_reads_no_image()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "compose.yaml"), "mine");

        var run = await Run("server", "init", "--version", "1.0.0", "--dir", _dir);

        Assert.Equal(ExitCodes.Usage, run.Exit);
        Assert.Contains("already holds an installation", run.Stderr);
        Assert.Equal("mine", File.ReadAllText(Path.Combine(_dir, "compose.yaml")));
        Assert.DoesNotContain(_docker.Calls, c => c.StartsWith("create", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Init_writes_only_into_a_new_or_empty_folder()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "README.md"), "the repository's own");

        var run = await Run("server", "init", "--version", "1.0.0", "--dir", _dir);

        Assert.Equal(ExitCodes.Usage, run.Exit);
        Assert.Contains("not empty", run.Stderr);
        Assert.Equal("the repository's own", File.ReadAllText(Path.Combine(_dir, "README.md")));
        Assert.DoesNotContain(_docker.Calls, c => c.StartsWith("create", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Init_refuses_when_docker_still_has_the_volumes_of_an_earlier_installation_in_the_folder()
    {
        VolumesOf(ServerFolder.ProjectNameFor(_dir), "postgres", "secrets");

        var run = await Run("server", "init", "--version", "1.0.0", "--dir", _dir);

        Assert.Equal(ExitCodes.Configuration, run.Exit);
        Assert.Contains("docker volume rm", run.Stderr);
        Assert.False(Directory.Exists(_dir));
    }

    [Fact]
    public async Task Nothing_starts_stops_or_deletes_when_the_compose_project_belongs_to_another_folder()
    {
        await Init();
        _docker.Owners = "/home/someone/queuey\n";

        var start = await Run("server", "start", "--dir", _dir);
        var stop = await Run("server", "stop", "--dir", _dir);
        var delete = await Run("server", "stop", "--delete-data", "--yes", "--dir", _dir);
        var upgrade = await Run("server", "upgrade", "--version", "1.1.0", "--dir", _dir);

        foreach (var run in new[] { start, stop, delete, upgrade })
        {
            Assert.Equal(ExitCodes.Configuration, run.Exit);
            Assert.Contains("belongs to the installation in /home/someone/queuey", run.Stderr);
        }
        Assert.DoesNotContain(_docker.Calls, c => c is "compose up -d" or "compose stop" || c.Contains("down", StringComparison.Ordinal) || c.Contains("backup", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_folder_init_made_does_not_start_when_a_port_listens_beyond_127_0_0_1()
    {
        await Init();
        _docker.Config = $$"""{"name":"{{ServerFolder.ProjectNameFor(_dir)}}","services":{"server":{"ports":[{"host_ip":"127.0.0.1","published":"8080"}]},"console":{"ports":[{"published":"3000"}]} } }""";

        var run = await Run("server", "start", "--dir", _dir);

        Assert.Equal(ExitCodes.Configuration, run.Exit);
        Assert.Contains("console publishes port 3000 on more than 127.0.0.1", run.Stderr);
        Assert.DoesNotContain("compose up -d", _docker.Calls);
    }

    [Theory]
    [InlineData("")]
    [InlineData("latest")]
    [InlineData("1.0")]
    public async Task Init_takes_only_a_pinned_version(string version)
    {
        var run = await Run("server", "init", "--dir", _dir, "--version", version);

        Assert.Equal(ExitCodes.Usage, run.Exit);
        Assert.False(Directory.Exists(_dir));
    }

    [Fact]
    public async Task Init_with_a_version_option_but_no_value_is_refused_and_does_not_fall_back_to_the_default()
    {
        var run = await Run("server", "init", "--dir", _dir, "--version");

        Assert.Equal(ExitCodes.Usage, run.Exit);
        Assert.False(Directory.Exists(_dir));
        Assert.DoesNotContain(_docker.Calls, c => c.StartsWith("create", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Init_without_a_version_sets_up_the_server_version_the_cli_was_released_with()
    {
        _docker.Images[ServerFolder.ServerImage(ServerFolder.DefaultVersion)] = Package(ServerFolder.DefaultVersion);

        var run = await Run("server", "init", "--dir", _dir, "--accept-terms", "selfhost-1.0");

        Assert.Equal(ExitCodes.Success, run.Exit);
        Assert.Equal(ServerFolder.DefaultVersion, ServerFolder.ReadEnv(Path.Combine(_dir, ".env"))["QUEUEY_VERSION"]);
        Assert.Contains($"create {ServerFolder.ServerImage(ServerFolder.DefaultVersion)}", _docker.Calls);
        Assert.Contains($"Queuey {ServerFolder.DefaultVersion} is set up in {_dir}", run.Stdout);
    }

    [Fact]
    public async Task Init_with_a_version_sets_up_that_version_and_not_the_default()
    {
        var run = await Run("server", "init", "--version", "1.1.0", "--dir", _dir, "--accept-terms", "selfhost-1.0");

        Assert.Equal(ExitCodes.Success, run.Exit);
        Assert.Equal("1.1.0", ServerFolder.ReadEnv(Path.Combine(_dir, ".env"))["QUEUEY_VERSION"]);
        Assert.Equal("name: queuey # 1.1.0", File.ReadAllText(Path.Combine(_dir, "compose.yaml")));
        Assert.Contains("Queuey 1.1.0 is set up", run.Stdout);
        Assert.DoesNotContain(_docker.Calls, c => c.StartsWith("create", StringComparison.Ordinal) && !c.EndsWith(":1.1.0", StringComparison.Ordinal));
    }

    [Fact]
    public void The_default_server_version_is_pinned_and_is_the_one_the_usage_text_names()
    {
        // Standardversjonen står også i brukerteksten (Usage.Text er en const); hev begge sammen.
        Assert.True(ServerFolder.IsPinnedVersion(ServerFolder.DefaultVersion));
        Assert.Contains($"The version is {ServerFolder.DefaultVersion}, the one this CLI", Usage.Text);
    }

    [Fact]
    public async Task An_image_that_is_not_here_and_cannot_be_pulled_leaves_no_folder_behind()
    {
        var run = await Run("server", "init", "--version", "9.9.9", "--dir", _dir);

        Assert.Equal(ExitCodes.Configuration, run.Exit);
        Assert.Contains("could not be pulled", run.Stderr);
        Assert.Contains("pull --quiet ghcr.io/queuey-ai/server:9.9.9", _docker.Calls);
        Assert.False(Directory.Exists(_dir));
    }

    [Fact]
    public async Task A_version_whose_image_carries_no_package_is_refused()
    {
        _docker.Images["ghcr.io/queuey-ai/server:0.9.0"] = new Dictionary<string, string>();

        var run = await Run("server", "init", "--version", "0.9.0", "--dir", _dir);

        Assert.Equal(ExitCodes.Configuration, run.Exit);
        Assert.Contains("has no Compose package", run.Stderr);
        Assert.False(Directory.Exists(_dir));
        Assert.Contains("rm container-1", _docker.Calls);
    }

    [Fact]
    public async Task Without_docker_every_verb_says_what_to_install()
    {
        _docker.Missing = true;

        var run = await Run("server", "status", "--dir", _dir);

        Assert.Equal(ExitCodes.Configuration, run.Exit);
        Assert.Contains("docker command was not found", run.Stderr);
        Assert.Contains("Docker Desktop", run.Stderr);
    }

    [Fact]
    public async Task A_verb_on_a_folder_without_an_installation_says_how_to_make_one()
    {
        var run = await Run("server", "start", "--dir", _dir);

        Assert.Equal(ExitCodes.Configuration, run.Exit);
        Assert.Contains("`queuey server init`", run.Stderr);
    }

    // ── stop ────────────────────────────────────────────────────────────

    [Fact]
    public async Task Stop_keeps_the_data()
    {
        await Init();

        var run = await Run("server", "stop", "--dir", _dir);

        Assert.Equal(ExitCodes.Success, run.Exit);
        Assert.Contains("compose stop", _docker.Calls);
        Assert.DoesNotContain(_docker.Calls, c => c.Contains("down", StringComparison.Ordinal));
        Assert.Contains("The data is kept", run.Stdout);
    }

    [Fact]
    public async Task Deleting_the_data_without_a_terminal_needs_yes_and_deletes_nothing_without_it()
    {
        await Init();

        var run = await Run("server", "stop", "--delete-data", "--dir", _dir);

        Assert.Equal(ExitCodes.Usage, run.Exit);
        Assert.Contains("--yes", run.Stderr);
        Assert.DoesNotContain(_docker.Calls, c => c.Contains("down", StringComparison.Ordinal) || c == "compose stop");
    }

    [Theory]
    [InlineData("")]
    [InlineData("yes")]
    [InlineData("DELETE it")]
    public async Task At_a_terminal_only_the_word_delete_deletes(string answer)
    {
        await Init();
        ServerCommand.IsTerminal = () => true;
        ServerCommand.ReadLine = () => answer;

        var run = await Run("server", "stop", "--delete-data", "--dir", _dir);

        Assert.Equal(ExitCodes.Usage, run.Exit);
        Assert.Contains("Nothing was deleted", run.Stdout);
        Assert.DoesNotContain(_docker.Calls, c => c.Contains("down", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Deleting_the_data_removes_the_volumes_and_the_developer_and_keeps_the_configuration()
    {
        await Init();
        VolumesOf(ServerFolder.ProjectNameFor(_dir));
        File.WriteAllText(Path.Combine(_dir, "developer.json"), "{}");
        File.WriteAllText(Path.Combine(_dir, "app-key.json"), "{}");

        var run = await Run("server", "stop", "--delete-data", "--yes", "--dir", _dir);

        Assert.Equal(ExitCodes.Success, run.Exit);
        Assert.Contains("compose down --volumes --remove-orphans", _docker.Calls);
        Assert.False(File.Exists(Path.Combine(_dir, "developer.json")));
        Assert.False(File.Exists(Path.Combine(_dir, "app-key.json")), "the key belonged to the data that is gone");
        Assert.True(File.Exists(Path.Combine(_dir, ".env")));
        Assert.True(File.Exists(Path.Combine(_dir, "compose.yaml")));
    }

    // Docker har volumene testen legger inn, uavhengig av vakten; down fjerner dem den effektive konfigurasjonen navngir.
    [Fact]
    public async Task Deleting_the_data_removes_only_this_installations_volumes_and_not_another_installations()
    {
        string other = Path.Combine(_root, "other");
        Assert.Equal(ExitCodes.Success, (await Run("server", "init", "--version", "1.0.0", "--dir", other, "--accept-terms", "selfhost-1.0")).Exit);
        await Init();
        string own = ServerFolder.ProjectNameFor(_dir), theirs = ServerFolder.ProjectNameFor(other);
        VolumesOf(own);
        VolumesOf(theirs);
        VolumesOf("myapp");

        var run = await Run("server", "stop", "--delete-data", "--yes", "--dir", _dir);

        Assert.Equal(ExitCodes.Success, run.Exit);
        Assert.Equal(new[] { $"{own}_postgres", $"{own}_redis", $"{own}_secrets" }, _docker.VolumesRemoved);
        Assert.Empty(VolumesLeft(own));
        Assert.Equal(3, VolumesLeft(theirs).Length);
        Assert.Equal(3, VolumesLeft("myapp").Length);
        Assert.Contains("Deleted the data.", run.Stdout);
    }

    // Security review 2026-12-08, rettet før 1.0.1: vakten så bare på containere, men down --volumes sletter volumer. Med
    // COMPOSE_PROJECT_NAME=myapp i skallet (fra direnv, for eksempel) og myapp tatt ned uten -v, slik at bare volumene står
    // igjen, slettet stop --delete-data myapps volumer, sa «Deleted the data.» og slettet developer.json og app-key.json.
    [Fact]
    public async Task Deleting_the_data_refuses_when_the_environment_names_another_project_that_has_volumes_and_no_containers()
    {
        await Init();
        string own = ServerFolder.ProjectNameFor(_dir);
        VolumesOf(own);
        VolumesOf("myapp");
        File.WriteAllText(Path.Combine(_dir, "developer.json"), "{}");
        File.WriteAllText(Path.Combine(_dir, "app-key.json"), "{}");
        _environment["COMPOSE_PROJECT_NAME"] = "myapp";
        _docker.Owners = "";

        var run = await Run("server", "stop", "--delete-data", "--yes", "--dir", _dir);

        Assert.Equal(ExitCodes.Configuration, run.Exit);
        Assert.Equal(
            $"Config error: Docker Compose reads the installation in {_dir} as the project 'myapp', but its .env names " +
            $"'{own}', so deleting the data could delete another project's volumes. Nothing was stopped or deleted.\n" + ForeignAction,
            run.Stderr.Replace("\r\n", "\n").Trim());
        AssertNothingDeleted(run);
        Assert.Equal(3, VolumesLeft("myapp").Length);
        Assert.Equal(3, VolumesLeft(own).Length);
        Assert.True(File.Exists(Path.Combine(_dir, "app-key.json")));
    }

    // Compose godtar «export COMPOSE_PROJECT_NAME=…» i .env (prøvd mot Compose 5.8, 2026-12-09). Før rettingen leste vakten
    // ikke navnet da, og sjekket ingenting.
    [Fact]
    public async Task Deleting_the_data_reads_the_project_name_from_an_export_line_in_env()
    {
        await Init();
        string own = ServerFolder.ProjectNameFor(_dir), envFile = Path.Combine(_dir, ".env");
        File.WriteAllLines(envFile, File.ReadAllLines(envFile).Select(l => l.StartsWith("COMPOSE_PROJECT_NAME=", StringComparison.Ordinal) ? "export " + l : l));
        VolumesOf(own);
        VolumesOf("myapp");
        _environment["COMPOSE_PROJECT_NAME"] = "myapp";

        var refused = await Run("server", "stop", "--delete-data", "--yes", "--dir", _dir);
        _environment.Remove("COMPOSE_PROJECT_NAME");
        var deleted = await Run("server", "stop", "--delete-data", "--yes", "--dir", _dir);

        Assert.Equal(ExitCodes.Configuration, refused.Exit);
        Assert.Contains($"as the project 'myapp', but its .env names '{own}'", refused.Stderr);
        Assert.Equal(ExitCodes.Success, deleted.Exit);
        Assert.Empty(VolumesLeft(own));
        Assert.Equal(3, VolumesLeft("myapp").Length);
    }

    // Et volum med eget name (fra en override, eller fra en COMPOSE_FILE som peker et annet sted) er ikke installasjonens,
    // selv når prosjektet er det.
    [Fact]
    public async Task Deleting_the_data_refuses_when_a_volume_is_named_after_another_project()
    {
        await Init();
        string project = ServerFolder.ProjectNameFor(_dir);
        VolumesOf("myapp", "postgres");
        _docker.Config = $$"""{"name":"{{project}}","volumes":{"postgres":{"name":"myapp_postgres"},"secrets":{"name":"{{project}}_secrets"} } }""";

        var run = await Run("server", "stop", "--delete-data", "--yes", "--dir", _dir);

        Assert.Equal(ExitCodes.Configuration, run.Exit);
        Assert.StartsWith(
            $"Config error: The volume 'postgres' of the installation in {_dir} is named 'myapp_postgres', not '{project}_postgres', " +
            "so deleting the data could delete another project's volume. Nothing was stopped or deleted.\n",
            run.Stderr.Replace("\r\n", "\n"));
        AssertNothingDeleted(run);
        Assert.Contains("myapp_postgres", _docker.DockerVolumes.Keys);
    }

    // Med COMPOSE_FILE fra skallet tar Compose prosjektnavnet fra .env, men volumene fra den andre filen (prøvd mot Compose
    // 5.8): down ville fjernet <eget>_store, som ikke finnes, latt installasjonens egne volumer stå og meldt at dataene var
    // slettet.
    [Fact]
    public async Task Deleting_the_data_refuses_when_the_environment_sets_compose_file()
    {
        await Init();
        string own = ServerFolder.ProjectNameFor(_dir);
        VolumesOf(own);
        _docker.ComposeFiles[MyAppCompose] = ("myapp", new[] { "store" });
        _environment["COMPOSE_FILE"] = MyAppCompose;

        var run = await Run("server", "stop", "--delete-data", "--yes", "--dir", _dir);

        Assert.Equal(ExitCodes.Configuration, run.Exit);
        Assert.Equal(EnvironmentRefusal("COMPOSE_FILE"), run.Stderr.Replace("\r\n", "\n").Trim());
        AssertNothingDeleted(run);
        Assert.Equal(3, VolumesLeft(own).Length);
    }

    // COMPOSE_ENV_FILES erstatter .env for Compose (prøvd mot Compose 5.8), så navnet kan komme fra en annen fil.
    [Fact]
    public async Task Deleting_the_data_refuses_when_the_environment_sets_compose_env_files()
    {
        await Init();
        VolumesOf(ServerFolder.ProjectNameFor(_dir));
        _environment["COMPOSE_ENV_FILES"] = "/home/someone/myapp/.env";

        var run = await Run("server", "stop", "--delete-data", "--yes", "--dir", _dir);

        Assert.Equal(ExitCodes.Configuration, run.Exit);
        Assert.Equal(EnvironmentRefusal("COMPOSE_ENV_FILES"), run.Stderr.Replace("\r\n", "\n").Trim());
        AssertNothingDeleted(run);
    }

    // down --volumes fjerner ikke et external volum, så navnet på det stopper ikke slettingen.
    [Fact]
    public async Task Deleting_the_data_is_not_refused_for_an_external_volume_with_another_name()
    {
        await Init();
        string project = ServerFolder.ProjectNameFor(_dir);
        VolumesOf(project, "postgres");
        _docker.DockerVolumes["shared-backups"] = "";
        _docker.Config = $$"""{"name":"{{project}}","volumes":{"postgres":{"name":"{{project}}_postgres"},"shared":{"name":"shared-backups","external":true} } }""";

        var run = await Run("server", "stop", "--delete-data", "--yes", "--dir", _dir);

        Assert.Equal(ExitCodes.Success, run.Exit);
        Assert.Equal(new[] { $"{project}_postgres" }, _docker.VolumesRemoved);
        Assert.Contains("shared-backups", _docker.DockerVolumes.Keys);
    }

    // Prøvd mot Compose 5.8 (2026-12-09): et volum en container utenfor prosjektet bruker, blir stående, og down ender
    // likevel med 0. Da er dataene ikke slettet, og developer.json og app-key.json beholdes.
    [Fact]
    public async Task Deleting_the_data_says_which_volumes_are_left_when_down_could_not_remove_them_and_keeps_the_local_files()
    {
        await Init();
        string own = ServerFolder.ProjectNameFor(_dir);
        VolumesOf(own);
        _docker.InUse.Add($"{own}_secrets");
        File.WriteAllText(Path.Combine(_dir, "developer.json"), "{}");
        File.WriteAllText(Path.Combine(_dir, "app-key.json"), "{}");

        var run = await Run("server", "stop", "--delete-data", "--yes", "--dir", _dir);

        Assert.Equal(ExitCodes.RuntimeError, run.Exit);
        Assert.Equal(
            $"Error: docker compose down --volumes ended without an error, but these volumes of the installation in {_dir} are still there: " +
            $"{own}_secrets. A container outside the installation may still use them. developer.json and app-key.json in the folder were kept.\n" +
            $"  → See which containers use them with `docker ps -a --filter volume={own}_secrets`, remove those, and run " +
            "`queuey server stop --delete-data` again.",
            run.Stderr.Replace("\r\n", "\n").Trim());
        Assert.Equal(new[] { $"{own}_secrets" }, VolumesLeft(own));
        Assert.DoesNotContain("Deleted the data", run.Stdout);
        Assert.True(File.Exists(Path.Combine(_dir, "developer.json")));
        Assert.True(File.Exists(Path.Combine(_dir, "app-key.json")));
    }

    [Fact]
    public async Task Deleting_the_data_keeps_the_local_files_when_it_cannot_check_that_the_volumes_are_gone()
    {
        await Init();
        VolumesOf(ServerFolder.ProjectNameFor(_dir));
        File.WriteAllText(Path.Combine(_dir, "developer.json"), "{}");
        _docker.FailAfterDown.Add("volume ls --quiet");

        var run = await Run("server", "stop", "--delete-data", "--yes", "--dir", _dir);

        Assert.Equal(ExitCodes.RuntimeError, run.Exit);
        Assert.Equal(
            "Error: docker compose down --volumes ended without an error, but whether the installation's volumes are gone could not be checked. " +
            "developer.json and app-key.json in the folder were kept.\n" +
            "  → See what is left with `docker volume ls`, and run `queuey server stop --delete-data` again.",
            run.Stderr.Replace("\r\n", "\n").Trim());
        Assert.DoesNotContain("Deleted the data", run.Stdout);
        Assert.True(File.Exists(Path.Combine(_dir, "developer.json")));
    }

    // Kan det ikke sjekkes før down om installasjonen har datavolumer, stoppes og slettes ingenting.
    [Fact]
    public async Task Deleting_the_data_stops_nothing_when_it_cannot_check_which_volumes_are_there()
    {
        await Init();
        VolumesOf(ServerFolder.ProjectNameFor(_dir));
        _docker.Fail.Add("volume ls --quiet");

        var run = await Run("server", "stop", "--delete-data", "--yes", "--dir", _dir);

        Assert.Equal(ExitCodes.RuntimeError, run.Exit);
        Assert.Equal(
            $"Error: Whether the installation in {_dir} has data volumes could not be checked, so nothing was stopped or deleted.\n" +
            "  → Check that `docker volume ls` answers, and run `queuey server stop --delete-data` again.",
            run.Stderr.Replace("\r\n", "\n").Trim());
        AssertNothingDeleted(run);
    }

    // Tredje runde av reviewen: containere laget fra mappen i et annet prosjekt enn det config gir nå, som en mappe init laget
    // og som ble startet med et annet COMPOSE_PROJECT_NAME av en CLI fra før start nektet det. down ville bommet på volumene.
    [Fact]
    public async Task Deleting_the_data_refuses_when_the_installation_runs_under_another_project_than_compose_reads_now()
    {
        await Init();
        string own = ServerFolder.ProjectNameFor(_dir);
        _docker.Containers.Add(("mine", _dir));
        VolumesOf("mine");
        File.WriteAllText(Path.Combine(_dir, "developer.json"), "{}");

        var run = await Run("server", "stop", "--delete-data", "--yes", "--dir", _dir);

        Assert.Equal(ExitCodes.Configuration, run.Exit);
        Assert.Equal(
            $"Config error: The installation in {_dir} has containers in the Compose project 'mine', but Docker Compose reads the folder as " +
            $"the project '{own}' now, so deleting the data would miss the installation's own volumes. Nothing was stopped or deleted.\n" +
            "  → If 'mine' is the project this installation runs as, write COMPOSE_PROJECT_NAME=mine in .env in the folder, and run the command again.",
            run.Stderr.Replace("\r\n", "\n").Trim());
        AssertNothingDeleted(run);
        Assert.Equal(3, VolumesLeft("mine").Length);
        Assert.True(File.Exists(Path.Combine(_dir, "developer.json")));
    }

    // Vedtatt 2026-12-10: navngir ikke .env prosjektet, kan ingen si sikkert hvilket prosjekt installasjonen kjører som, og
    // sletting nektes før noe stoppes. En mappe satt opp for hånd, startet med COMPOSE_PROJECT_NAME=mine i skallet: uten
    // variabelen leser Compose den som pakkens queuey, og down --volumes fant ingenting og endte med 0 (prøvd mot Compose 5.8).
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Deleting_the_data_in_a_folder_whose_env_names_no_project_refuses_and_leaves_what_runs(bool containersRun)
    {
        await HandMade();
        _environment["COMPOSE_PROJECT_NAME"] = "mine";
        var api = new FakeQueuey(me: "{}", tenants: """[{"publicId":"ten_1","queues":[]}]""");
        _docker.Ps = Ps(("server", "running", "healthy", 0), ("migrate", "exited", "", 0));
        await CliHarness.RunAsync(() => CliEntry.RunAsync(new[] { "server", "start", "--dir", _dir, "--no-test" }), api.Handler);
        Assert.Contains(("mine", _dir), _docker.Containers);
        if (!containersRun)
            _docker.Containers.Clear(); // tatt ned uten -v: bare volumene står
        File.WriteAllText(Path.Combine(_dir, "developer.json"), "{}");
        File.WriteAllText(Path.Combine(_dir, "app-key.json"), "{}");
        _environment.Remove("COMPOSE_PROJECT_NAME");
        _docker.Calls.Clear();

        var run = await Run("server", "stop", "--delete-data", "--yes", "--dir", _dir);

        Assert.Equal(ExitCodes.Configuration, run.Exit);
        Assert.Equal(
            $"Config error: The installation in {_dir} does not name its Docker Compose project in .env, so which volumes belong to it cannot " +
            "be determined. Nothing was stopped or deleted.\n" +
            $"  → Write COMPOSE_PROJECT_NAME=<name> in the .env file in {_dir}, using the project name the installation runs as, then run the " +
            $"command again. Run `docker ps -a --filter label=com.docker.compose.project.working_dir={_dir}` to see which project its containers belong to.",
            run.Stderr.Replace("\r\n", "\n").Trim());
        AssertNothingDeleted(run);
        Assert.Equal(containersRun, _docker.Containers.Contains(("mine", _dir)));
        Assert.Equal(3, VolumesLeft("mine").Length);
        Assert.True(File.Exists(Path.Combine(_dir, "developer.json")));
        Assert.True(File.Exists(Path.Combine(_dir, "app-key.json")));
    }

    // mine er tatt ned uten -v, så bare volumene står, og ingen av volumene config navngir for installasjonen finnes. Da er
    // ingen data slettet. down kjøres likevel, så det som kjørte i prosjektet, stoppes som før.
    [Fact]
    public async Task Deleting_the_data_says_no_data_was_deleted_when_none_of_the_installations_volumes_are_there()
    {
        await Init();
        string own = ServerFolder.ProjectNameFor(_dir);
        VolumesOf("mine");
        File.WriteAllText(Path.Combine(_dir, "developer.json"), "{}");
        File.WriteAllText(Path.Combine(_dir, "app-key.json"), "{}");

        var run = await Run("server", "stop", "--delete-data", "--yes", "--dir", _dir);

        Assert.Equal(ExitCodes.Success, run.Exit);
        Assert.Equal(
            $"No data volumes were found for the installation in {_dir} as the project '{own}', so no data was deleted. " +
            "developer.json and app-key.json in the folder were kept.\n" +
            "If the installation was started under another project name, write COMPOSE_PROJECT_NAME=<name> in .env in the folder and run " +
            "`queuey server stop --delete-data` again.",
            run.Stdout.Replace("\r\n", "\n").Trim());
        Assert.Contains("compose down --volumes --remove-orphans", _docker.Calls);
        Assert.Equal(3, VolumesLeft("mine").Length);
        Assert.True(File.Exists(Path.Combine(_dir, "developer.json")));
        Assert.True(File.Exists(Path.Combine(_dir, "app-key.json")));
    }

    // En ny kjøring etter en vellykket sletting feiler ikke i et skript.
    [Fact]
    public async Task Deleting_the_data_a_second_time_exits_0_and_says_no_data_was_deleted()
    {
        await Init();
        string own = ServerFolder.ProjectNameFor(_dir);
        VolumesOf(own);
        File.WriteAllText(Path.Combine(_dir, "developer.json"), "{}");

        var first = await Run("server", "stop", "--delete-data", "--yes", "--dir", _dir);
        var second = await Run("server", "stop", "--delete-data", "--yes", "--dir", _dir);

        Assert.Equal(ExitCodes.Success, first.Exit);
        Assert.Contains("Deleted the data.", first.Stdout);
        Assert.Equal(ExitCodes.Success, second.Exit);
        Assert.StartsWith($"No data volumes were found for the installation in {_dir} as the project '{own}', so no data was deleted.\n",
            second.Stdout.Replace("\r\n", "\n"));
        Assert.DoesNotContain("Deleted the data", second.Stdout);
    }

    // Som Compose: linjene leses i rekkefølge, og den siste vinner, med eller uten export.
    [Fact]
    public void A_variable_in_env_is_the_last_line_for_it_with_or_without_export()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllLines(Path.Combine(_dir, ".env"), new[] { "export X=a", "X=b", "export X=c" });

        Assert.Equal("c", new ServerFolder(_dir).ComposeVariable("X"));
        File.WriteAllLines(Path.Combine(_dir, ".env"), new[] { "export X=a", "X=b" });
        Assert.Equal("b", new ServerFolder(_dir).ComposeVariable("X"));
    }

    // COMPOSE_ENV_FILES bestemmer om .env leses i det hele tatt, så den nektes ved sletting også når .env har samme verdi.
    [Fact]
    public async Task Deleting_the_data_refuses_compose_env_files_in_the_environment_even_when_env_has_the_same_value()
    {
        await Init();
        File.AppendAllText(Path.Combine(_dir, ".env"), "COMPOSE_ENV_FILES=/home/someone/myapp/.env\n");
        _environment["COMPOSE_ENV_FILES"] = "/home/someone/myapp/.env";

        var run = await Run("server", "stop", "--delete-data", "--yes", "--dir", _dir);

        Assert.Equal(ExitCodes.Configuration, run.Exit);
        Assert.Equal(EnvironmentRefusal("COMPOSE_ENV_FILES"), run.Stderr.Replace("\r\n", "\n").Trim());
        AssertNothingDeleted(run);
    }

    [Fact]
    public async Task Deleting_the_data_keeps_the_local_files_when_compose_cannot_read_the_folder_after_down()
    {
        await Init();
        VolumesOf(ServerFolder.ProjectNameFor(_dir));
        File.WriteAllText(Path.Combine(_dir, "developer.json"), "{}");
        File.WriteAllText(Path.Combine(_dir, "app-key.json"), "{}");
        _docker.FailAfterDown.Add("compose config --format json");

        var run = await Run("server", "stop", "--delete-data", "--yes", "--dir", _dir);

        Assert.Equal(ExitCodes.RuntimeError, run.Exit);
        Assert.StartsWith(
            "Error: docker compose down --volumes ended without an error, but whether the installation's volumes are gone could not be checked. " +
            "developer.json and app-key.json in the folder were kept.\n",
            run.Stderr.Replace("\r\n", "\n"));
        Assert.DoesNotContain("Deleted the data", run.Stdout);
        Assert.True(File.Exists(Path.Combine(_dir, "developer.json")));
        Assert.True(File.Exists(Path.Combine(_dir, "app-key.json")));
    }

    // Start leser prosjektnavnet også fra «export COMPOSE_PROJECT_NAME=…», som Compose.
    [Fact]
    public async Task Start_reads_the_project_name_from_an_export_line_in_env()
    {
        await Init();
        string own = ServerFolder.ProjectNameFor(_dir), envFile = Path.Combine(_dir, ".env");
        File.WriteAllLines(envFile, File.ReadAllLines(envFile).Select(l => l.StartsWith("COMPOSE_PROJECT_NAME=", StringComparison.Ordinal) ? "export " + l : l));
        _environment["COMPOSE_PROJECT_NAME"] = "myapp";

        var refused = await Run("server", "start", "--dir", _dir);
        _environment.Remove("COMPOSE_PROJECT_NAME");
        var api = new FakeQueuey(me: "{}", tenants: """[{"publicId":"ten_1","queues":[]}]""");
        _docker.Ps = Ps(("server", "running", "healthy", 0), ("migrate", "exited", "", 0));
        var started = await CliHarness.RunAsync(() => CliEntry.RunAsync(new[] { "server", "start", "--dir", _dir, "--no-test" }), api.Handler);

        Assert.Equal(ExitCodes.Configuration, refused.Exit);
        Assert.Contains($"as the project 'myapp', but its .env names '{own}', so starting it", refused.Stderr);
        Assert.DoesNotContain("Docker Compose reads the installation", started.Stderr);
        Assert.Contains("compose up -d", _docker.Calls);
        Assert.Contains((own, _dir), _docker.Containers);
    }

    // Security review 2026-12-08, andre runde: en mappe satt opp for hånd fra .env.example navngir ikke prosjektet i .env,
    // og der hoppet vakten over alt. Compose tar da prosjektet fra skallet (prøvd mot Compose 5.8), så det nektes.
    [Fact]
    public async Task Deleting_the_data_in_a_folder_set_up_by_hand_refuses_when_the_environment_names_a_project()
    {
        await HandMade();
        VolumesOf("queuey");
        VolumesOf("myapp");
        File.WriteAllText(Path.Combine(_dir, "developer.json"), "{}");
        _environment["COMPOSE_PROJECT_NAME"] = "myapp";

        var run = await Run("server", "stop", "--delete-data", "--yes", "--dir", _dir);

        Assert.Equal(ExitCodes.Configuration, run.Exit);
        Assert.Equal(
            "Config error: COMPOSE_PROJECT_NAME is set in the environment this command runs in, and Docker Compose uses it instead of what the " +
            $"installation in {_dir} sets itself, so deleting the data could delete another project's volumes or leave the installation's own. " +
            "Nothing was stopped or deleted.\n" +
            "  → If 'myapp' is the project this installation runs as, write COMPOSE_PROJECT_NAME=myapp in .env in the folder. Otherwise unset " +
            "COMPOSE_PROJECT_NAME in the environment this command runs in. Then run the command again. `docker compose config` in the folder " +
            "shows what Compose reads.",
            run.Stderr.Replace("\r\n", "\n").Trim());
        AssertNothingDeleted(run);
        Assert.Equal(3, VolumesLeft("myapp").Length);
        Assert.Equal(3, VolumesLeft("queuey").Length);
        Assert.True(File.Exists(Path.Combine(_dir, "developer.json")));
    }

    // Uten navnet i .env tar Compose både prosjektet og volumene fra filen COMPOSE_FILE peker på (prøvd mot Compose 5.8):
    // down ville slettet alt den filen deklarerer.
    [Fact]
    public async Task Deleting_the_data_in_a_folder_set_up_by_hand_refuses_when_the_environment_sets_compose_file()
    {
        await HandMade();
        VolumesOf("queuey");
        VolumesOf("myapp", "store");
        _docker.ComposeFiles[MyAppCompose] = ("myapp", new[] { "store" });
        _environment["COMPOSE_FILE"] = MyAppCompose;

        var run = await Run("server", "stop", "--delete-data", "--yes", "--dir", _dir);

        Assert.Equal(ExitCodes.Configuration, run.Exit);
        Assert.Equal(EnvironmentRefusal("COMPOSE_FILE"), run.Stderr.Replace("\r\n", "\n").Trim());
        AssertNothingDeleted(run);
        Assert.Contains("myapp_store", _docker.DockerVolumes.Keys);
    }

    [Fact]
    public async Task Deleting_the_data_in_a_folder_set_up_by_hand_refuses_when_the_environment_sets_compose_env_files()
    {
        await HandMade();
        _environment["COMPOSE_ENV_FILES"] = "/home/someone/myapp/.env";

        var run = await Run("server", "stop", "--delete-data", "--yes", "--dir", _dir);

        Assert.Equal(ExitCodes.Configuration, run.Exit);
        Assert.Equal(EnvironmentRefusal("COMPOSE_ENV_FILES"), run.Stderr.Replace("\r\n", "\n").Trim());
        AssertNothingDeleted(run);
    }

    // Security review 2026-12-08, andre runde: start og upgrade hadde samme navnekonflikt. up -d ville laget containere i
    // prosjektet myapp som monterte myapps volumer, og upgrade ville tatt backup i det.
    [Fact]
    public async Task Start_and_upgrade_refuse_before_anything_when_the_environment_names_another_project()
    {
        await Init();
        VolumesOf("myapp");
        _environment["COMPOSE_PROJECT_NAME"] = "myapp";

        var start = await Run("server", "start", "--dir", _dir);
        var upgrade = await Run("server", "upgrade", "--version", "1.1.0", "--dir", _dir);

        foreach (var run in new[] { start, upgrade })
        {
            Assert.Equal(ExitCodes.Configuration, run.Exit);
            Assert.Equal(
                $"Config error: Docker Compose reads the installation in {_dir} as the project 'myapp', but its .env names " +
                $"'{ServerFolder.ProjectNameFor(_dir)}', so starting it could use another project's containers and volumes. " +
                "Nothing was started or changed.\n" +
                "  → Unset COMPOSE_PROJECT_NAME, COMPOSE_FILE and COMPOSE_ENV_FILES in the environment this command runs in, and run the command again. " +
                "`docker compose config` in the folder shows what Compose reads.",
                run.Stderr.Replace("\r\n", "\n").Trim());
        }
        Assert.DoesNotContain(_docker.Calls, c => c.Contains("up -d", StringComparison.Ordinal) || c.Contains("backup", StringComparison.Ordinal));
        Assert.Equal("name: queuey # 1.0.0", File.ReadAllText(Path.Combine(_dir, "compose.yaml")));
    }

    [Fact]
    public async Task Start_refuses_before_anything_when_the_environment_sets_compose_file()
    {
        await Init();
        _docker.ComposeFiles[MyAppCompose] = ("myapp", new[] { "store" });
        _environment["COMPOSE_FILE"] = MyAppCompose;

        var run = await Run("server", "start", "--dir", _dir);

        Assert.Equal(ExitCodes.Configuration, run.Exit);
        Assert.StartsWith(
            "Config error: COMPOSE_FILE is set in the environment this command runs in, and Docker Compose uses it instead of what the " +
            $"installation in {_dir} sets itself, so starting it could use another project's containers and volumes. Nothing was started or changed.\n",
            run.Stderr.Replace("\r\n", "\n"));
        Assert.DoesNotContain(_docker.Calls, c => c.Contains("up -d", StringComparison.Ordinal));
    }

    // I en mappe satt opp for hånd kan skallets COMPOSE_PROJECT_NAME være brukerens bevisste navn på prosjektet; start nekter
    // ikke der, så de installasjonene virker som før i 1.0.1.
    [Fact]
    public async Task Start_in_a_folder_set_up_by_hand_still_uses_a_project_name_from_the_environment()
    {
        await HandMade();
        _environment["COMPOSE_PROJECT_NAME"] = "mine";
        var api = new FakeQueuey(me: "{}", tenants: """[{"publicId":"ten_1","queues":[]}]""");
        _docker.Ps = Ps(("server", "running", "healthy", 0), ("migrate", "exited", "", 0));

        var run = await CliHarness.RunAsync(() => CliEntry.RunAsync(new[] { "server", "start", "--dir", _dir, "--no-test" }), api.Handler);

        Assert.DoesNotContain("Docker Compose reads the installation", run.Stderr);
        Assert.Contains("compose up -d", _docker.Calls);
    }

    private const string MyAppCompose = "/home/someone/myapp/compose.yaml";

    private string ForeignAction =>
        "  → Unset COMPOSE_PROJECT_NAME, COMPOSE_FILE and COMPOSE_ENV_FILES in the environment this command runs in. " +
        $"Check that the .env and compose.override.yaml files in {_dir} refer only to this installation and its volumes, then run the command again. " +
        $"Run `docker compose config` in {_dir} to see the configuration Docker Compose will use.";

    private string EnvironmentRefusal(string variable) =>
        $"Config error: {variable} is set in the environment this command runs in, and Docker Compose uses it instead of what the " +
        $"installation in {_dir} sets itself, so deleting the data could delete another project's volumes or leave the installation's own. " +
        "Nothing was stopped or deleted.\n" + ForeignAction;

    private void AssertNothingDeleted(CliRun run)
    {
        Assert.Empty(_docker.VolumesRemoved);
        Assert.DoesNotContain(_docker.Calls, c => c.Contains("down", StringComparison.Ordinal) || c.Contains(" stop", StringComparison.Ordinal));
        Assert.DoesNotContain("Deleted the data", run.Stdout);
    }

    // Docker har prosjektets volumer slik Compose lager dem: <prosjekt>_<nøkkel>, merket med prosjektet.
    private void VolumesOf(string project, params string[] keys)
    {
        foreach (string key in keys.Length > 0 ? keys : FakeDocker.PackageVolumes)
            _docker.DockerVolumes[$"{project}_{key}"] = project;
    }

    private string[] VolumesLeft(string project)
        => _docker.DockerVolumes.Where(v => v.Value == project).Select(v => v.Key).Order(StringComparer.Ordinal).ToArray();

    // En mappe satt opp for hånd fra pakken: .env navngir ikke prosjektet, og init har ikke skrevet noen tilstand.
    private async Task HandMade()
    {
        await Init();
        string envFile = Path.Combine(_dir, ".env");
        File.WriteAllLines(envFile, File.ReadAllLines(envFile).Where(l => !l.StartsWith("COMPOSE_PROJECT_NAME=", StringComparison.Ordinal)));
        File.Delete(Path.Combine(_dir, ServerFolder.StateFile));
    }

    // ── upgrade ─────────────────────────────────────────────────────────

    [Fact]
    public async Task Upgrade_backs_up_first_then_swaps_the_package_and_keeps_what_is_the_installations()
    {
        await Init();
        string secret = File.ReadAllText(Path.Combine(_dir, "oidc-client-secret"));
        const string developer = """{"email":"d@x","password":"pw","subject":"sub-1"}""";
        File.WriteAllText(Path.Combine(_dir, "developer.json"), developer);
        WriteKey();
        File.AppendAllText(Path.Combine(_dir, ".env"), "MY_OWN=kept\n");
        File.WriteAllText(Path.Combine(_dir, "compose.override.yaml"), "services: {} # mine");
        Directory.CreateDirectory(Path.Combine(_dir, "license"));
        File.WriteAllText(Path.Combine(_dir, "license", "queuey.license"), "signed");
        _docker.Calls.Clear();

        var api = new FakeQueuey(me: "{}", tenants: """[{"publicId":"ten_1","queues":[]}]""");
        var run = await CliHarness.RunAsync(() => CliEntry.RunAsync(new[] { "server", "upgrade", "--version", "1.1.0", "--dir", _dir, "--no-test" }), api.Handler);

        Assert.Equal(ExitCodes.Success, run.Exit);
        int backup = _docker.Calls.IndexOf("compose run --rm backup");
        int plan = _docker.Calls.IndexOf("compose run --rm migrate migrate plan");
        int up = _docker.Calls.IndexOf("compose up -d");
        Assert.True(backup >= 0 && backup < plan && plan < up, string.Join(" | ", _docker.Calls));

        Assert.Equal("name: queuey # 1.1.0", File.ReadAllText(Path.Combine(_dir, "compose.yaml")));
        Assert.True(File.Exists(Path.Combine(_dir, "docs", "upgrade.md")));
        Assert.False(File.Exists(Path.Combine(_dir, "docs", "operations.md")), "a file the new package no longer has goes");

        var env = ServerFolder.ReadEnv(Path.Combine(_dir, ".env"));
        Assert.Equal("1.1.0", env["QUEUEY_VERSION"]);
        Assert.Equal("kept", env["MY_OWN"]);
        Assert.Equal(secret, File.ReadAllText(Path.Combine(_dir, "oidc-client-secret")));
        Assert.Equal("services: {} # mine", File.ReadAllText(Path.Combine(_dir, "compose.override.yaml")));
        Assert.Equal("signed", File.ReadAllText(Path.Combine(_dir, "license", "queuey.license")));
        Assert.Equal(developer, File.ReadAllText(Path.Combine(_dir, "developer.json")));
    }

    [Fact]
    public async Task A_failed_backup_upgrades_nothing()
    {
        await Init();
        _docker.Fail.Add("compose run --rm backup");

        var run = await Run("server", "upgrade", "--version", "1.1.0", "--dir", _dir);

        Assert.Equal(ExitCodes.RuntimeError, run.Exit);
        Assert.Contains("nothing was upgraded", run.Stderr);
        Assert.Equal("1.0.0", ServerFolder.ReadEnv(Path.Combine(_dir, ".env"))["QUEUEY_VERSION"]);
        Assert.Equal("name: queuey # 1.0.0", File.ReadAllText(Path.Combine(_dir, "compose.yaml")));
        Assert.DoesNotContain("compose up -d", _docker.Calls);
    }

    [Fact]
    public async Task Upgrade_without_a_version_is_refused_before_anything_runs()
    {
        await Init();
        _docker.Calls.Clear();

        var run = await Run("server", "upgrade", "--dir", _dir);

        Assert.Equal(ExitCodes.Usage, run.Exit);
        Assert.Contains("--version", run.Stderr);
        Assert.Equal(new[] { "compose version --short" }, _docker.Calls);
        Assert.Equal("1.0.0", ServerFolder.ReadEnv(Path.Combine(_dir, ".env"))["QUEUEY_VERSION"]);
    }

    [Fact]
    public async Task Upgrade_to_the_version_it_runs_is_refused_before_anything_runs()
    {
        await Init();
        _docker.Calls.Clear();

        var run = await Run("server", "upgrade", "--version", "1.0.0", "--dir", _dir);

        Assert.Equal(ExitCodes.Usage, run.Exit);
        Assert.Equal(new[] { "compose version --short" }, _docker.Calls);
    }

    // ── status, logs ────────────────────────────────────────────────────

    [Fact]
    public async Task Status_is_running_only_when_every_service_is_healthy_and_the_one_shots_ended_well()
    {
        await Init();
        _docker.Ps = Ps(("server", "running", "healthy", 0), ("console", "running", "healthy", 0), ("migrate", "exited", "", 0));

        var running = await Run("server", "status", "--dir", _dir, "--json");
        _docker.Ps = Ps(("server", "running", "unhealthy", 0), ("migrate", "exited", "", 0));
        var degraded = await Run("server", "status", "--dir", _dir);
        _docker.Ps = Ps(("server", "exited", "", 143), ("migrate", "exited", "", 0));
        var stopped = await Run("server", "status", "--dir", _dir);

        Assert.Equal(ExitCodes.Success, running.Exit);
        Assert.Contains("\"state\": \"running\"", running.Stdout);
        Assert.Equal(ExitCodes.RuntimeError, degraded.Exit);
        Assert.Contains(": degraded", degraded.Stdout);
        Assert.Equal(ExitCodes.RuntimeError, stopped.Exit);
        Assert.Contains(": stopped", stopped.Stdout);
        Assert.Contains("the data is kept", stopped.Stdout);
    }

    // ── status: lisensen (steg 1.3) ─────────────────────────────────────

    private const string FrozenFree = """
        {
          "edition": "free",
          "plan": "Free",
          "state": "frozen",
          "reason": "The installation received 7,412 events in the last 30 days, and Free covers 5,000. No license file.",
          "receivedLimit": 5000,
          "receivedLastDays": 7412,
          "volumeWindowDays": 30,
          "installationId": "6f1c2e7a-0d7b-4c55-9a43-2a1b3c4d5e6f",
          "installedAt": "2026-11-01T08:00:00+00:00",
          "version": "1.0.0",
          "activationCode": "QY1.abc-def_123"
        }
        """;

    private const string License = "compose exec -T server dotnet Queuey.Server.dll license --format json";

    private async Task RunningInstallation()
    {
        await Init();
        _docker.Ps = Ps(("server", "running", "healthy", 0), ("console", "running", "healthy", 0), ("migrate", "exited", "", 0));
    }

    [Fact]
    public async Task Status_shows_the_license_under_the_services_with_the_volume_and_the_activation_code()
    {
        await RunningInstallation();
        _docker.License = new DockerResult(0, FrozenFree, "");

        var run = await Run("server", "status", "--dir", _dir);

        Assert.Equal(ExitCodes.Success, run.Exit);
        Assert.Contains(License, _docker.Calls);
        string[] lines = run.Stdout.TrimEnd().Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        int license = Array.FindIndex(lines, l => l.StartsWith("License:", StringComparison.Ordinal));
        Assert.True(license > Array.FindIndex(lines, l => l.TrimStart().StartsWith("server ", StringComparison.Ordinal)), run.Stdout);
        Assert.Equal(new[]
        {
            "License: Free, frozen. The installation received 7,412 events in the last 30 days, and Free covers 5,000. No license file.",
            "  Volume over 30 days: 7,412 received events, of 5,000 covered",
            "  Activation code: QY1.abc-def_123",
        }, lines[license..]);
    }

    [Fact]
    public async Task A_license_in_grace_says_it_has_expired_and_until_when_it_counts()
    {
        await RunningInstallation();
        _docker.License = new DockerResult(0, """
            {"edition":"custom","plan":"Team","state":"grace","reason":"The license expired on 2026-11-20.\u001b[2J",
             "licenseId":"lic-42","customer":"Acme","environment":"production","expiresAt":"2026-11-20T00:00:00+00:00",
             "graceEndsAt":"2026-12-04T00:00:00+00:00","receivedLastDays":120000,"volumeWindowDays":30,"version":"1.0.0"}
            """, "");

        var run = await Run("server", "status", "--dir", _dir);

        Assert.Equal(ExitCodes.Success, run.Exit);
        Assert.Contains("License: Team, expired, counts until 2026-12-04. The license expired on 2026-11-20. [2J", run.Stdout);
        Assert.False(run.Stdout.Contains('\u001b'), "the escape character from the server reached the terminal");
        Assert.Contains("  lic-42 for Acme (production), expires 2026-11-20", run.Stdout);
        Assert.Contains("  Volume over 30 days: 120,000 received events, with no limit", run.Stdout);
        Assert.Contains("  No activation code yet", run.Stdout);
    }

    [Fact]
    public async Task Status_json_carries_the_servers_license_object_unchanged()
    {
        await RunningInstallation();
        _docker.License = new DockerResult(0, FrozenFree, "");

        var run = await Run("server", "status", "--dir", _dir, "--json");

        Assert.Equal(ExitCodes.Success, run.Exit);
        using var status = System.Text.Json.JsonDocument.Parse(run.Stdout);
        using var server = System.Text.Json.JsonDocument.Parse(FrozenFree);
        Assert.True(System.Text.Json.JsonElement.DeepEquals(server.RootElement, status.RootElement.GetProperty("license")), run.Stdout);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, status.RootElement.GetProperty("licenseUnavailable").ValueKind);
    }

    [Fact]
    public async Task A_server_from_before_the_license_command_shows_the_services_as_before_and_says_why_there_is_no_license()
    {
        await RunningInstallation();

        var text = await Run("server", "status", "--dir", _dir);
        var json = await Run("server", "status", "--dir", _dir, "--json");

        Assert.Equal(ExitCodes.Success, text.Exit);
        Assert.Contains(": running", text.Stdout);
        Assert.Contains("License: not available from this server version.", text.Stdout);
        Assert.DoesNotContain("Unknown command", text.Stdout + text.Stderr);
        Assert.Equal(ExitCodes.Success, json.Exit);
        using var status = System.Text.Json.JsonDocument.Parse(json.Stdout);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, status.RootElement.GetProperty("license").ValueKind);
        Assert.Equal("not available from this server version.", status.RootElement.GetProperty("licenseUnavailable").GetString());
    }

    [Fact]
    public async Task Status_does_not_ask_a_server_that_is_not_running_for_its_license()
    {
        await Init();
        _docker.License = new DockerResult(0, FrozenFree, "");
        _docker.Ps = Ps(("server", "exited", "", 143), ("console", "running", "healthy", 0), ("migrate", "exited", "", 0));
        var degraded = await Run("server", "status", "--dir", _dir);
        _docker.Ps = Ps(("server", "exited", "", 143), ("migrate", "exited", "", 0));
        var stopped = await Run("server", "status", "--dir", _dir, "--json");

        Assert.DoesNotContain(_docker.Calls, c => c.Contains("license", StringComparison.Ordinal));
        Assert.Equal(ExitCodes.RuntimeError, degraded.Exit);
        Assert.Contains("License: not read, because the server is not running.", degraded.Stdout);
        Assert.Equal(ExitCodes.RuntimeError, stopped.Exit);
        Assert.Contains("\"license\": null", stopped.Stdout);
    }

    [Theory]
    [InlineData(0, "{\"edition\":\"free\",\"plan\":\"Free\",\"state\":\"free\",\"volumeWindowDays\":30,\"version\":\"1.0.0\"}", "", "License: Free")]
    [InlineData(0, "Starting Queuey …", "", "License: not read: the server's answer is not a license.")]
    [InlineData(0, "[1,2]", "", "License: not read: the server's answer is not a license.")]
    [InlineData(1, "", "The license could not be read: the database did not answer.", "License: not read. The license could not be read: the database did not answer.")]
    [InlineData(2, "", "Unknown command 'license'.", "License: not available from this server version.")]
    public async Task The_license_never_changes_the_exit_code_of_status(int exit, string stdout, string stderr, string shown)
    {
        await Init();
        _docker.License = new DockerResult(exit, stdout, stderr);

        _docker.Ps = Ps(("server", "running", "healthy", 0), ("migrate", "exited", "", 0));
        var running = await Run("server", "status", "--dir", _dir);
        _docker.Ps = Ps(("server", "running", "unhealthy", 0), ("migrate", "exited", "", 0));
        var degraded = await Run("server", "status", "--dir", _dir);

        Assert.Equal(ExitCodes.Success, running.Exit);
        Assert.Contains(shown, running.Stdout);
        Assert.Equal(ExitCodes.RuntimeError, degraded.Exit);
        Assert.Contains(shown, degraded.Stdout);
    }

    [Fact]
    public async Task A_server_that_does_not_answer_about_its_license_does_not_hold_status_up()
    {
        await RunningInstallation();
        _docker.LicenseDelay = ct => Task.Delay(Timeout.InfiniteTimeSpan, ct);
        TimeSpan before = ServerLicense.Timeout;
        ServerLicense.Timeout = TimeSpan.FromMilliseconds(200);
        try
        {
            var run = await Run("server", "status", "--dir", _dir);

            Assert.Equal(ExitCodes.Success, run.Exit);
            Assert.Contains("License: not read: the server did not answer within 0.2 seconds.", run.Stdout);
        }
        finally
        {
            ServerLicense.Timeout = before;
        }
    }

    [Fact]
    public void Compose_ps_is_read_as_one_object_per_line_and_as_one_list()
    {
        const string lines = "{\"Service\":\"server\",\"State\":\"running\",\"Health\":\"healthy\",\"ExitCode\":0}\n{\"Service\":\"migrate\",\"State\":\"exited\",\"Health\":\"\",\"ExitCode\":1}\n";
        const string list = "[{\"Service\":\"server\",\"State\":\"running\",\"Health\":\"healthy\",\"ExitCode\":0},{\"Service\":\"migrate\",\"State\":\"exited\",\"Health\":\"\",\"ExitCode\":1}]";

        foreach (string output in new[] { lines, list })
        {
            var services = Installation.ParseServices(output);
            Assert.Equal(new[] { "migrate", "server" }, services.Select(s => s.Service));
            Assert.False(services[0].Completed);
            Assert.True(services[1].Running);
        }
        Assert.Empty(Installation.ParseServices(""));
    }

    [Fact]
    public async Task Logs_passes_the_services_and_options_to_compose()
    {
        await Init();

        var run = await Run("server", "logs", "server", "migrate", "--tail", "50", "--since", "10m", "--dir", _dir);

        Assert.Equal(ExitCodes.Success, run.Exit);
        Assert.Contains("compose logs --tail 50 --since 10m server migrate", _docker.Calls);
    }

    [Fact]
    public async Task An_unknown_server_subcommand_lists_the_ones_there_are()
    {
        var run = await Run("server", "deploy");

        Assert.Equal(ExitCodes.Usage, run.Exit);
        Assert.Contains("init | start | status | logs | stop | upgrade", run.Stderr);
    }

    // ── start og testleveringen ─────────────────────────────────────────

    [Fact]
    public async Task The_first_start_makes_an_account_of_its_own_when_the_person_only_sees_the_platforms()
    {
        await Init();
        WriteDeveloper();
        var api = new FakeQueuey(me: """{"licenses":[{"licensePublicId":"lic_platform","role":"Viewer","accessSource":"platform"}]}""",
            tenants: "[]");

        var run = await Start(api);

        Assert.Equal(ExitCodes.Success, run.Exit);
        Assert.Contains("evt_test reached a receiver on this machine", run.Stdout.Replace("went in through the ingress and ", ""));
        var keys = api.Handler.Requests.Select(r => r.Key).ToList();
        Assert.Contains("POST /onboarding", keys);
        Assert.Contains("POST /tenants", keys);
        Assert.Contains("POST /licenses/lic_own/apikeys/starter", keys);
        // Som utvikleren, med kontoens lisens; testleveringen etterpå med nøkkelen alene, som lager køen med PUT /queues.
        Assert.All(api.Handler.Requests.Where(r => r.Path == "/tenants"), r => Assert.Equal("lic_own", api.LicenseOf(r)));
        RecordedRequest made = api.Handler.Requests.Single(r => r.Key == "PUT /queues");
        Assert.Equal(MintedKey, api.HeaderOf(made, "X-Api-Key"));
        Assert.Null(api.LicenseOf(made));
        Assert.DoesNotContain("POST /queues", keys);
    }

    [Fact]
    public async Task The_test_delivery_uses_the_keys_workspace_and_the_queue_it_made_before()
    {
        await Init();
        WriteDeveloper();
        var api = new FakeQueuey(
            me: """{"licenses":[{"licensePublicId":"lic_platform","role":"Viewer","accessSource":"platform"},{"licensePublicId":"lic_mine","role":"Owner","accessSource":"direct"}]}""",
            tenants: """[{"publicId":"ten_1","queues":[{"publicId":"que_old","name":"server-test","archivedAtUtc":"2026-11-01T00:00:00Z"},{"publicId":"que_1","name":"server-test","archivedAtUtc":null}]}]""");

        var run = await Start(api);

        Assert.Equal(ExitCodes.Success, run.Exit);
        var keys = api.Handler.Requests.Select(r => r.Key).ToList();
        Assert.DoesNotContain("POST /onboarding", keys);
        Assert.DoesNotContain("PUT /queues", keys);
        Assert.Contains("GET /tenants/ten_1/queues", keys);
        Assert.Contains("PATCH /queues/que_1/delivery", keys);
        Assert.Equal(MintedKey, api.HeaderOf(api.Handler.Requests.Single(r => r.Key == "PATCH /queues/que_1/delivery"), "X-Api-Key"));
    }

    [Fact]
    public async Task A_test_queue_that_is_only_there_archived_skips_the_test_and_says_what_to_do()
    {
        await Init();
        WriteDeveloper();
        WriteKey();
        var api = new FakeQueuey(me: """{"licenses":[{"licensePublicId":"lic_mine","role":"Owner","accessSource":"direct"}]}""",
            tenants: """[{"publicId":"ten_1","queues":[{"publicId":"que_old","name":"server-test","archivedAtUtc":"2026-11-01T00:00:00Z"}]}]""");

        var run = await Start(api);

        Assert.Equal(ExitCodes.Success, run.Exit);
        Assert.Empty(api.Steps);
        Assert.DoesNotContain("PUT /queues", api.Handler.Requests.Select(r => r.Key));
        Assert.Contains("Test delivery skipped: the queue server-test in workspace ten_1 is archived, so the test does not use it. " +
                        "Restore the queue in the console, then run this command again.", run.Stdout);
        Assert.DoesNotContain("Test delivery …", run.Stdout);
    }

    [Fact]
    public async Task An_event_that_never_reaches_the_receiver_fails_start_and_says_where_to_look()
    {
        await Init();
        WriteDeveloper();
        var api = new FakeQueuey(me: """{"licenses":[{"licensePublicId":"lic_mine","role":"Owner","accessSource":"direct"}]}""",
            tenants: """[{"publicId":"ten_1","queues":[{"publicId":"que_1","name":"server-test","archivedAtUtc":null}]}]""") { Delivers = false };
        TimeSpan before = TestDelivery.Timeout;
        TestDelivery.Timeout = TimeSpan.FromMilliseconds(300);
        try
        {
            var run = await Start(api);

            Assert.Equal(ExitCodes.RuntimeError, run.Exit);
            Assert.Contains("did not reach the receiver on this machine within 0 s.", run.Stderr);
            Assert.DoesNotContain("status", run.Stderr);
            Assert.Contains("queuey server logs server", run.Stderr);
        }
        finally
        {
            TestDelivery.Timeout = before;
        }
    }

    // Funnet 2026-12-04 i en ende-til-ende-kjøring: mottakeren stoppet etter testen, og køen sto igjen i Deliver mot en
    // adresse ingen lytter på. Neste event til køen ble holdt for en mottaker som aldri kommer tilbake.
    [Fact]
    public async Task A_queue_from_before_is_set_to_deliver_before_the_test_and_to_log_only_once_the_event_is_delivered()
    {
        await Init();
        WriteDeveloper();
        var api = new FakeQueuey(me: """{"licenses":[{"licensePublicId":"lic_mine","role":"Owner","accessSource":"direct"}]}""",
            tenants: """[{"publicId":"ten_1","queues":[{"publicId":"que_1","name":"server-test","archivedAtUtc":null}]}]""");

        var run = await Start(api);

        Assert.Equal(ExitCodes.Success, run.Exit);
        Assert.Equal(new[] { "mode 3", "address", "event", "mode 1" }, api.Steps);
        Assert.All(api.Handler.Requests.Where(r => r.Method == HttpMethod.Patch), r => Assert.StartsWith("/queues/que_1", r.Path));
        Assert.Contains("(queue server-test, now set to log only).", run.Stdout);
        Assert.DoesNotContain("still sends events", run.Stdout + run.Stderr);
    }

    [Fact]
    public async Task A_new_queue_is_set_to_deliver_once_and_to_log_only_after_the_test()
    {
        await Init();
        WriteDeveloper();
        var api = new FakeQueuey(me: """{"licenses":[{"licensePublicId":"lic_mine","role":"Owner","accessSource":"direct"}]}""",
            tenants: """[{"publicId":"ten_1","queues":[]}]""");

        var run = await Start(api);

        Assert.Equal(ExitCodes.Success, run.Exit);
        Assert.Contains("PUT /queues", api.Handler.Requests.Select(r => r.Key));
        Assert.Equal(new[] { "mode 3", "address", "event", "mode 1" }, api.Steps);
    }

    [Fact]
    public async Task A_failed_test_delivery_leaves_the_queue_delivering_so_the_failure_can_be_looked_at()
    {
        await Init();
        WriteDeveloper();
        var api = new FakeQueuey(me: """{"licenses":[{"licensePublicId":"lic_mine","role":"Owner","accessSource":"direct"}]}""",
            tenants: """[{"publicId":"ten_1","queues":[{"publicId":"que_1","name":"server-test","archivedAtUtc":null}]}]""") { Delivers = false };
        TimeSpan before = TestDelivery.Timeout;
        TestDelivery.Timeout = TimeSpan.FromMilliseconds(300);
        try
        {
            var run = await Start(api);

            Assert.Equal(ExitCodes.RuntimeError, run.Exit);
            Assert.Equal(new[] { "mode 3", "address", "event" }, api.Steps);
            Assert.DoesNotContain("log only", run.Stdout + run.Stderr);
        }
        finally
        {
            TestDelivery.Timeout = before;
        }
    }

    [Fact]
    public async Task A_queue_that_cannot_be_set_to_log_only_does_not_fail_start_and_is_named_in_one_line()
    {
        await Init();
        WriteDeveloper();
        var api = new FakeQueuey(me: """{"licenses":[{"licensePublicId":"lic_mine","role":"Owner","accessSource":"direct"}]}""",
            tenants: """[{"publicId":"ten_1","queues":[{"publicId":"que_1","name":"server-test","archivedAtUtc":null}]}]""") { RefusesLogOnly = true };

        var run = await Start(api);

        Assert.Equal(ExitCodes.Success, run.Exit);
        Assert.Equal(new[] { "mode 3", "address", "event", "mode 1" }, api.Steps);
        Assert.Contains("evt_test went in through the ingress and reached a receiver on this machine", run.Stdout);
        Assert.Contains("(queue server-test).", run.Stdout);
        string warning = Assert.Single(run.Stderr.Split('\n'), line => line.Contains("server-test", StringComparison.Ordinal));
        // API-ets svar slutter med punktum; setningen får likevel bare ett.
        Assert.Equal("Queue `server-test` still sends events to a stopped receiver, so those events are being held. " +
                     "Set the queue to log-only in the console. The change failed: PATCH /queues/que_1 answered 500: mode not saved.",
                     warning.TrimEnd('\r'));
    }

    // Funnet 2026-12-04 i en ende-til-ende-kjøring: en fryst installasjon ble startet på nytt, og start endte med exit 1 fordi
    // endringen som setter køen til levering ble avvist. Installasjonen kjørte, og frysingen er ikke en feil ved starten.
    [Fact]
    public async Task A_frozen_installation_skips_the_test_delivery_and_start_succeeds()
    {
        await Init();
        WriteDeveloper();
        var api = new FakeQueuey(me: """{"licenses":[{"licensePublicId":"lic_mine","role":"Owner","accessSource":"direct"}]}""",
            tenants: """[{"publicId":"ten_1","queues":[{"publicId":"que_1","name":"server-test","archivedAtUtc":null}]}]""")
        { RefusesChangesWith = "installation_frozen", KeyRefusedWith = "installation_frozen" };
        WriteKey(); // Nøkkelen fra før virker i en fryst installasjon: den leser, og testen kjører til den første endringen.

        var run = await Start(api);

        Assert.Equal(ExitCodes.Success, run.Exit);
        Assert.Equal(new[] { "mode 3" }, api.Steps);
        Assert.Contains(Environment.NewLine +
                        "Test delivery skipped: this installation is frozen, so Queuey could not switch queue `server-test` to delivery mode. " +
                        "Existing delivery continues. Run `queuey server license` for details." + Environment.NewLine, run.Stdout);
        Assert.DoesNotContain("Test delivery …", run.Stdout);
        Assert.DoesNotContain("went in through the ingress", run.Stdout);
        Assert.DoesNotContain("Queuey error", run.Stderr);
    }

    [Fact]
    public async Task A_frozen_installation_without_the_test_queue_skips_the_test_delivery_too()
    {
        await Init();
        WriteDeveloper();
        var api = new FakeQueuey(me: """{"licenses":[{"licensePublicId":"lic_mine","role":"Owner","accessSource":"direct"}]}""",
            tenants: """[{"publicId":"ten_1","queues":[]}]""")
        { RefusesChangesWith = "installation_frozen", KeyRefusedWith = "installation_frozen" };
        WriteKey();

        var run = await Start(api);

        Assert.Equal(ExitCodes.Success, run.Exit);
        Assert.Empty(api.Steps);
        Assert.Contains("PUT /queues", api.Handler.Requests.Select(r => r.Key));
        Assert.Contains("Test delivery skipped: this installation is frozen, so Queuey could not switch queue `server-test` to delivery mode. " +
                        "Existing delivery continues. Run `queuey server license` for details.", run.Stdout);
    }

    [Fact]
    public async Task A_change_refused_for_another_reason_still_fails_start()
    {
        await Init();
        WriteDeveloper();
        var api = new FakeQueuey(me: """{"licenses":[{"licensePublicId":"lic_mine","role":"Owner","accessSource":"direct"}]}""",
            tenants: """[{"publicId":"ten_1","queues":[{"publicId":"que_1","name":"server-test","archivedAtUtc":null}]}]""")
        { RefusesChangesWith = "forbidden" };

        var run = await Start(api);

        Assert.Equal(ExitCodes.RuntimeError, run.Exit);
        Assert.Contains("answered 403", run.Stderr);
        Assert.DoesNotContain("skipped", run.Stdout);
    }

    [Fact]
    public async Task The_first_start_creates_the_developer_with_a_private_password_file_and_never_shows_the_admin_password()
    {
        await Init();
        var keycloak = new FakeKeycloak(createStatus: System.Net.HttpStatusCode.Created);

        var run = await CliHarness.RunAsync(() => CliEntry.RunAsync(new[] { "server", "start", "--no-test", "--dir", _dir }), keycloak.Handler);

        Assert.Equal(ExitCodes.Success, run.Exit);
        string file = Path.Combine(_dir, "developer.json");
        Assert.Contains("\"subject\": \"kc-user-1\"", File.ReadAllText(file));
        Assert.Contains("\"password\": ", File.ReadAllText(file));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
        Assert.Contains("compose run --rm migrate bootstrap-admin --provider oidc --sub kc-user-1 --email developer@queuey.localhost --role Admin.Owner --yes", _docker.Calls);
        Assert.Contains("POST /admin/realms/queuey/clients", keycloak.Handler.Requests.Select(r => r.Key));
        Assert.DoesNotContain(_docker.AdminPassword, run.Stdout + run.Stderr);
        Assert.DoesNotContain(_docker.AdminPassword, string.Join(" ", _docker.Calls));
        Assert.All(keycloak.Handler.Requests, r => Assert.Equal("127.0.0.1", r.Uri.Host));
    }

    [Fact]
    public async Task A_developer_who_exists_already_gets_a_new_password_only_when_exactly_one_person_has_the_email()
    {
        await Init();
        var one = new FakeKeycloak(System.Net.HttpStatusCode.Conflict, found: """[{"id":"kc-existing"}]""");
        var run = await CliHarness.RunAsync(() => CliEntry.RunAsync(new[] { "server", "start", "--no-test", "--dir", _dir }), one.Handler);

        Assert.Equal(ExitCodes.Success, run.Exit);
        Assert.Contains("PUT /admin/realms/queuey/users/kc-existing/reset-password", one.Handler.Requests.Select(r => r.Key));

        File.Delete(Path.Combine(_dir, "developer.json"));
        var two = new FakeKeycloak(System.Net.HttpStatusCode.Conflict, found: """[{"id":"a"},{"id":"b"}]""");
        var refused = await CliHarness.RunAsync(() => CliEntry.RunAsync(new[] { "server", "start", "--no-test", "--dir", _dir }), two.Handler);

        Assert.Equal(ExitCodes.RuntimeError, refused.Exit);
        Assert.DoesNotContain(two.Handler.Requests, r => r.Method == HttpMethod.Put);
        Assert.False(File.Exists(Path.Combine(_dir, "developer.json")));
    }

    /// <summary>The Keycloak admin API, as the first start uses it.</summary>
    private sealed class FakeKeycloak
    {
        public FakeKeycloak(System.Net.HttpStatusCode createStatus, string found = "[]")
            => Handler = new RecordingHandler(request =>
            {
                string key = request.Key;
                if (key.EndsWith("/openid-connect/token", StringComparison.Ordinal))
                    return Json(System.Net.HttpStatusCode.OK, """{"access_token":"admin-token"}""");
                if (key == "POST /admin/realms/queuey/users")
                {
                    var created = new HttpResponseMessage(createStatus);
                    if (createStatus == System.Net.HttpStatusCode.Created)
                        created.Headers.Location = new Uri("http://127.0.0.1:8082/admin/realms/queuey/users/kc-user-1");
                    return created;
                }
                if (key == "GET /admin/realms/queuey/users") return Json(System.Net.HttpStatusCode.OK, found);
                if (request.Method == HttpMethod.Put) return new HttpResponseMessage(System.Net.HttpStatusCode.NoContent);
                if (key == "POST /admin/realms/queuey/clients") return new HttpResponseMessage(System.Net.HttpStatusCode.Created);
                // Nøkkelen første start lager, og spørsmålet om innloggingstjenesten.
                if (key == "GET /auth/me") return Json(System.Net.HttpStatusCode.OK, """{"licenses":[{"licensePublicId":"lic_mine","role":"Owner","accessSource":"direct"}]}""");
                if (key == "GET /tenants") return Json(System.Net.HttpStatusCode.OK, """[{"publicId":"ten_1","queues":[]}]""");
                if (key == "POST /licenses/lic_mine/apikeys/starter") return Json(System.Net.HttpStatusCode.OK, MintedAnswer);
                if (key == "GET /.well-known/oauth-authorization-server") return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
                throw new InvalidOperationException($"Unexpected {key}");
            });

        public RecordingHandler Handler { get; }

        private static HttpResponseMessage Json(System.Net.HttpStatusCode status, string body)
            => new(status) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
    }

    private void WriteDeveloper()
        => File.WriteAllText(Path.Combine(_dir, "developer.json"), """{"email":"developer@queuey.localhost","password":"pw","subject":"sub-1"}""");

    private void WriteKey(string tenant = "ten_1", string license = "lic_mine")
        => File.WriteAllText(Path.Combine(_dir, "app-key.json"), JsonSerializer.Serialize(new { apiKey = KeptKey, tenant, license }));

    // Liksomnøklene settes sammen av to deler, så en hemmelighetsskanner ikke tar dem for ekte.
    private static readonly string KeptKey = "qak_kept." + "s3cret";
    private static readonly string MintedKey = "qak_minted." + "s3cret";
    private static readonly string OtherKey = "qak_other." + "k";
    private static readonly string ProdKey = "qak_prod." + "k";
    private static readonly string OldKey = "qak_old." + "k";
    private static readonly string MineKey = "qak_mine." + "k";
    private static readonly string MintedAnswer = JsonSerializer.Serialize(new Dictionary<string, string> { ["api" + "Key"] = MintedKey });

    private async Task<CliRun> Start(FakeQueuey api, IReadOnlyDictionary<string, string>? env = null, params string[] more)
    {
        _docker.Ps = Ps(("server", "running", "healthy", 0), ("migrate", "exited", "", 0));
        return await CliHarness.RunAsync(() => CliEntry.RunAsync(new[] { "server", "start", "--dir", _dir }.Concat(more).ToArray()), api.Handler, env);
    }

    /// <summary>
    /// Keycloak, the API and the ingress of a local installation. The ingress delivers the event the way the server would:
    /// it posts it to the address the queue was given, with host.docker.internal as this machine.
    /// </summary>
    private sealed class FakeQueuey
    {
        private string? _deliveryUrl;

        public FakeQueuey(string me, string tenants) => Handler = new RecordingHandler(request => Answer(request, me, tenants));

        public RecordingHandler Handler { get; }
        public bool Delivers { get; init; } = true;

        /// <summary>Whether <c>PATCH /queues/{id}</c> with <c>mode: 1</c> (LogOnly) answers 500, as a server that fails it.</summary>
        public bool RefusesLogOnly { get; init; }

        /// <summary>
        /// The error code every change (<c>PUT /queues</c> and each <c>PATCH</c>) is refused with, as 403 in the API's
        /// error envelope; null when changes go through. <c>installation_frozen</c> is a frozen installation.
        /// </summary>
        public string? RefusesChangesWith { get; init; }

        /// <summary>Whether the installation's sign-in service is on: <c>/.well-known/oauth-authorization-server</c> answers 200, else 404.</summary>
        public bool SignIn { get; init; }

        /// <summary>The error code making the installation's key is refused with (403), as a frozen installation refuses it; null makes it.</summary>
        public string? KeyRefusedWith { get; init; }

        /// <summary>Whether every call with <c>X-Api-Key</c> is refused (401), as for a key that was revoked.</summary>
        public bool RejectsKey { get; init; }

        /// <summary>Whether every call with <c>X-Api-Key</c> is forbidden (403), as for a key someone narrowed.</summary>
        public bool NarrowsKey { get; init; }

        /// <summary>The passwords Keycloak's password policy refuses when the person is created.</summary>
        public HashSet<string> RefusedPasswords { get; } = new(StringComparer.Ordinal);

        /// <summary>The developer's password in Keycloak, once it created them; null signs in with any password.</summary>
        public string? Password { get; set; }

        /// <summary>The keys the API made.</summary>
        public int Minted { get; private set; }

        public string? LicenseOf(RecordedRequest request) => HeaderOf(request, "X-License-PublicId");

        // Etter referanse: to like GET /tenants er like som record, og IndexOf ville gitt headerne til den første.
        public string? HeaderOf(RecordedRequest request, string name)
            => Handler.Headers[Handler.Requests.FindIndex(r => ReferenceEquals(r, request))].TryGetValue(name, out string? value) ? value : null;

        /// <summary>The password each sign-in as the developer sent, in order.</summary>
        public IReadOnlyList<string> SignIns => Handler.Requests
            .Where(r => r.Key == "POST /realms/queuey/protocol/openid-connect/token")
            .Select(r => Form(r.Body)["password"]).ToList();

        private static Dictionary<string, string> Form(string? body)
            => (body ?? "").Split('&', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=', 2))
                .ToDictionary(p => Uri.UnescapeDataString(p[0].Replace('+', ' ')), p => p.Length > 1 ? Uri.UnescapeDataString(p[1].Replace('+', ' ')) : "");

        /// <summary>
        /// What the test delivery did to the queue and its event, in order: <c>mode 3</c> and <c>mode 1</c> for a mode set
        /// on the queue, <c>address</c>, <c>event</c> when the ingress took it, <c>status</c> when its status was read (which
        /// the key may not, so it should never be there).
        /// </summary>
        public IReadOnlyList<string> Steps => Handler.Requests.Select(Step).OfType<string>().ToList();

        private static string? Step(RecordedRequest request)
        {
            if (request.Method == HttpMethod.Patch && request.Path.EndsWith("/delivery", StringComparison.Ordinal))
                return "address";
            if (request.Method == HttpMethod.Patch && request.Path.StartsWith("/queues/", StringComparison.Ordinal)
                && request.Json.TryGetProperty("mode", out JsonElement mode))
                return $"mode {mode.GetInt32()}";
            if (request.Key.StartsWith("POST /events/", StringComparison.Ordinal))
                return "event";
            if (request.Key.StartsWith("GET /events/", StringComparison.Ordinal))
                return "status";
            return null;
        }

        private HttpResponseMessage Answer(RecordedRequest request, string me, string tenants)
        {
            string key = request.Key;
            if (key == "POST /realms/master/protocol/openid-connect/token")
                return Json("""{"access_token":"admin-token"}""");
            if (key.EndsWith("/openid-connect/token", StringComparison.Ordinal))
                return Password is null || Form(request.Body)["password"] == Password
                    ? Json("""{"access_token":"token"}""")
                    : new HttpResponseMessage(System.Net.HttpStatusCode.Unauthorized)
                    {
                        Content = new StringContent("""{"error":"invalid_grant","error_description":"Invalid user credentials"}"""),
                    };
            if (key == "POST /admin/realms/queuey/users")
            {
                string chosen = request.Json.GetProperty("credentials")[0].GetProperty("value").GetString()!;
                if (RefusedPasswords.Contains(chosen))
                    return new HttpResponseMessage(System.Net.HttpStatusCode.BadRequest)
                    {
                        Content = new StringContent("""{"errorMessage":"Password policy not met"}""", System.Text.Encoding.UTF8, "application/json"),
                    };
                Password = chosen;
                var created = new HttpResponseMessage(System.Net.HttpStatusCode.Created);
                created.Headers.Location = new Uri("http://127.0.0.1:8082/admin/realms/queuey/users/kc-user-1");
                return created;
            }
            if (key == "POST /admin/realms/queuey/clients") return new HttpResponseMessage(System.Net.HttpStatusCode.Created);
            if (key == "GET /.well-known/oauth-authorization-server")
                return SignIn ? Json("""{"issuer":"http://127.0.0.1:8080"}""") : new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
            bool withKey = HeaderOf(request, "X-Api-Key") is not null;
            // En nøkkel går alene: med et token hopper API-et over den, og lisensen er nøkkelens egen.
            if (withKey && (HeaderOf(request, "Authorization") is not null || LicenseOf(request) is not null))
                throw new InvalidOperationException($"{key} sent the key with a token or a license header");
            if (NarrowsKey && withKey)
                return new HttpResponseMessage(System.Net.HttpStatusCode.Forbidden)
                {
                    Content = new StringContent("{\"error\":{\"code\":\"forbidden\",\"message\":\"Forbidden.\"}}"),
                };
            if (RejectsKey && withKey)
                return new HttpResponseMessage(System.Net.HttpStatusCode.Unauthorized)
                {
                    Content = new StringContent("{\"error\":{\"code\":\"api_key_invalid\",\"message\":\"The key is not valid.\"}}"),
                };
            // Som API-et: installasjonens nøkkel gjelder ett arbeidsområde. Det som spør om hele lisensen (GET /tenants,
            // POST /queues), og eventene (event.read), får 403.
            if (withKey && (key is "GET /tenants" or "POST /queues" || key.StartsWith("GET /events/", StringComparison.Ordinal)))
                return new HttpResponseMessage(System.Net.HttpStatusCode.Forbidden)
                {
                    Content = new StringContent("{\"error\":{\"code\":\"forbidden\",\"message\":\"Forbidden.\"}}"),
                };
            if (key.StartsWith("POST /licenses/", StringComparison.Ordinal) && key.EndsWith("/apikeys/starter", StringComparison.Ordinal))
            {
                if (KeyRefusedWith is { } refused)
                    return new HttpResponseMessage(System.Net.HttpStatusCode.Forbidden)
                    {
                        Content = new StringContent("{\"error\":{\"code\":\"" + refused + "\",\"message\":\"Nothing new can be made.\"}}",
                            System.Text.Encoding.UTF8, "application/json"),
                    };
                Minted++;
                return Json(MintedAnswer);
            }
            if (key == "GET /auth/me") return Json(me);
            if (key == "POST /onboarding") return Json("""{"licenseId":"lic_own"}""");
            if (key == "GET /tenants") return Json(tenants);
            if (key.StartsWith("GET /tenants/", StringComparison.Ordinal) && key.EndsWith("/queues", StringComparison.Ordinal))
                return QueuesOf(tenants, key.Split('/')[2]) is { } queues
                    ? Json(queues)
                    : new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
            if (key == "POST /tenants") return Json("""{"publicId":"ten_new"}""");
            if (RefusesChangesWith is { } code && (key is "POST /queues" or "PUT /queues" || request.Method == HttpMethod.Patch))
                return new HttpResponseMessage(System.Net.HttpStatusCode.Forbidden)
                {
                    Content = new StringContent("{\"error\":{\"code\":\"" + code + "\",\"message\":\"Nothing new can be made or changed.\"}}",
                        System.Text.Encoding.UTF8, "application/json"),
                };
            if (key == "POST /queues") return Json("""{"publicId":"que_new"}""");
            if (key == "PUT /queues") return Json("""{"publicId":"que_new","displayName":"server-test","created":true,"hasDeliveryTarget":false}""");
            if (key.EndsWith("/delivery", StringComparison.Ordinal) && request.Method == HttpMethod.Patch)
            {
                _deliveryUrl = request.Json.GetProperty("url").GetString();
                return Json("{}");
            }
            if (RefusesLogOnly && request.Method == HttpMethod.Patch && request.Json.TryGetProperty("mode", out JsonElement mode) && mode.GetInt32() == 1)
                return new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError) { Content = new StringContent("mode not saved.") };
            if (request.Method == HttpMethod.Patch) return Json("{}");
            if (key.StartsWith("POST /events/", StringComparison.Ordinal))
            {
                if (Delivers)
                    _ = Task.Run(async () =>
                    {
                        using var deliver = new HttpClient();
                        await deliver.PostAsync(_deliveryUrl!.Replace("host.docker.internal", "127.0.0.1"),
                            new StringContent(request.Body!, System.Text.Encoding.UTF8, "application/json"));
                    });
                return new HttpResponseMessage(System.Net.HttpStatusCode.Accepted) { Content = new StringContent("""{"eventId":"evt_test"}""") };
            }
            if (key.StartsWith("GET /events/", StringComparison.Ordinal))
                return Json(Delivers ? """{"status":2}""" : """{"status":1}""");
            throw new InvalidOperationException($"Unexpected {key}");
        }

        private static HttpResponseMessage Json(string body)
            => new(System.Net.HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

        // GET /tenants/{t}/queues i formen API-et svarer (publicId, displayName, mode, archived …), laget av køene i tenants-lista; null når
        // arbeidsområdet ikke finnes.
        private static string? QueuesOf(string tenants, string tenant)
        {
            using JsonDocument all = JsonDocument.Parse(tenants);
            JsonElement found = all.RootElement.EnumerateArray()
                .FirstOrDefault(t => t.TryGetProperty("publicId", out JsonElement id) && id.GetString() == tenant);
            if (found.ValueKind != JsonValueKind.Object)
                return tenant == "ten_new" ? "[]" : null; // ten_new er det POST /tenants lager, uten køer.
            var queues = found.TryGetProperty("queues", out JsonElement listed) && listed.ValueKind == JsonValueKind.Array
                ? listed.EnumerateArray().Select(q => new
                {
                    publicId = q.GetProperty("publicId").GetString(),
                    displayName = q.GetProperty("name").GetString(),
                    mode = "LogOnly",
                    archived = q.TryGetProperty("archivedAtUtc", out JsonElement at) && at.ValueKind != JsonValueKind.Null,
                }).ToList<object>()
                : new List<object>();
            return JsonSerializer.Serialize(queues);
        }
    }

    // ── støtte ──────────────────────────────────────────────────────────

    private async Task Init()
    {
        var run = await Run("server", "init", "--version", "1.0.0", "--dir", _dir, "--accept-terms", "selfhost-1.0");
        Assert.Equal(ExitCodes.Success, run.Exit);
        _docker.Calls.Clear();
    }

    private static Task<CliRun> Run(params string[] args) => CliHarness.RunAsync(() => CliEntry.RunAsync(args));

    // Som hver pakke fra 1.0.1: terms-version sier hvilken versjon av vilkårene den krever. compose.yaml her krever ikke
    // linjen, så den falske Compose leser mappen uansett; TermsPackage gir en som krever den, og pakker uten terms-version
    // (før vilkårene) lages med LegacyPackage.
    private static Dictionary<string, string> Package(string version, params string[] more)
    {
        var files = new Dictionary<string, string>
        {
            ["compose.yaml"] = $"name: queuey # {version}", [".env.example"] = "QUEUEY_VERSION=", ["terms-version"] = "selfhost-1.0\n",
        };
        foreach (string file in more)
            files[file] = $"{file} of {version}";
        return files;
    }

    private static string Ps(params (string Service, string State, string Health, int Exit)[] services)
        => string.Join("\n", services.Select(s => $"{{\"Service\":\"{s.Service}\",\"State\":\"{s.State}\",\"Health\":\"{s.Health}\",\"ExitCode\":{s.Exit}}}"));

    /// <summary>
    /// Docker as the CLI uses it: images that carry a package (or none), <c>create</c>/<c>cp</c>/<c>rm</c>, and compose calls
    /// that succeed unless listed in <see cref="Fail"/>. Every call is recorded as its arguments joined by spaces.
    /// </summary>
    private sealed class FakeDocker
    {
        private string? _createdFrom;

        public Dictionary<string, Dictionary<string, string>> Images { get; } = new(StringComparer.Ordinal);
        public List<string> Calls { get; } = new();
        public HashSet<string> Fail { get; } = new(StringComparer.Ordinal);

        /// <summary>Calls that fail only once a <c>compose down</c> has run, as a Docker that stops answering halfway.</summary>
        public HashSet<string> FailAfterDown { get; } = new(StringComparer.Ordinal);
        private bool _downRan;

        /// <summary>The containers Docker has: the Compose project each is in, and the folder it was made from.</summary>
        public List<(string Project, string Folder)> Containers { get; } = new();

        /// <summary>The QUEUEY_ACCEPT_TERMS a call was given in its own environment, by the call's line; calls given none are not here.</summary>
        public Dictionary<string, string> AcceptTermsGiven { get; } = new(StringComparer.Ordinal);

        /// <summary>Calls that end with the given exit code and nothing on stdout, as a server command that refuses.</summary>
        public Dictionary<string, int> ExitWith { get; } = new(StringComparer.Ordinal);
        public bool Missing { get; set; }
        public string Ps { get; set; } = "";

        /// <summary>
        /// What <c>compose config</c> answers. Null answers as Compose 5.8 read a folder when tried (2026-12-09): the project
        /// from <c>-p</c>, else COMPOSE_PROJECT_NAME in the call's or the process's environment, else in the folder's
        /// <c>.env</c> (also as <c>export COMPOSE_PROJECT_NAME=…</c>), else the compose file's own name; the volumes of the
        /// package's compose.yaml, or of the file COMPOSE_FILE in the environment names (<see cref="ComposeFiles"/>), named
        /// after that project. Every port on 127.0.0.1.
        /// </summary>
        public string? Config { get; set; }

        /// <summary>Compose files outside the folder that COMPOSE_FILE can name, by path: their own name and their volumes.</summary>
        public Dictionary<string, (string Name, string[] Volumes)> ComposeFiles { get; } = new(StringComparer.Ordinal);

        /// <summary>The volumes Docker has, by name, with the Compose project each was made for. The tests put them here.</summary>
        public Dictionary<string, string> DockerVolumes { get; } = new(StringComparer.Ordinal);

        /// <summary>Volumes a container outside the installation uses: <c>down --volumes</c> leaves them and still ends with 0.</summary>
        public HashSet<string> InUse { get; } = new(StringComparer.Ordinal);

        /// <summary>The volumes <c>down --volumes</c> removed: those in the effective configuration, not external, there and not in use.</summary>
        public List<string> VolumesRemoved { get; } = new();
        public string Owners { get; set; } = "";
        public string AdminPassword { get; set; } = "adm1n-only-in-the-volume";

        /// <summary>What <c>license --format json</c> in the server container answers. A server without the command by default.</summary>
        public DockerResult License { get; set; } = new(2, "", "Unknown command 'license'. Use serve (default), migrate, bootstrap-admin, validate-config, setup or health.");

        /// <summary>When set, the license command waits for this before it answers, as a server that hangs.</summary>
        public Func<CancellationToken, Task>? LicenseDelay { get; set; }


        public async Task<DockerResult> RunAsync(DockerCall call, CancellationToken ct)
        {
            DockerResult result = Answer(call);
            if (LicenseDelay is not null && call.Args.Contains("license"))
                await LicenseDelay(ct);
            return result;
        }

        private DockerResult Answer(DockerCall call)
        {
            if (Missing)
                throw new Win32Exception("No such file or directory");
            string line = string.Join(" ", call.Args);
            Calls.Add(line);
            string? given = call.Environment?.GetValueOrDefault("QUEUEY_ACCEPT_TERMS");
            if (given is not null)
                AcceptTermsGiven[line] = given;
            if (Fail.Contains(line) || (_downRan && FailAfterDown.Contains(line)))
                return Done(1, "", "it failed");
            if (ExitWith.TryGetValue(line, out int exit))
                return Done(exit, "", "it refused");
            // Som Compose: en compose.yaml som krever QUEUEY_ACCEPT_TERMS (${…:?…}), kan ikke leses uten linjen i .env eller
            // variabelen i kallets miljø. ps, stop, down og logs finner likevel containerne etter etikettene når .env navngir
            // prosjektet (label-based mode).
            if (call.WorkingDirectory is { } folder && line != "compose version --short" && string.IsNullOrEmpty(given)
                && MissesAcceptedTerms(folder) && !LabelBased(call.Args, folder))
                return Done(1, "", "error while interpolating services.setup.environment.[]: required variable QUEUEY_ACCEPT_TERMS is missing a value");

            string[] a = call.Args.ToArray();
            switch (a[0])
            {
                case "image":
                    return Done(Images.ContainsKey(a[^1]) ? 0 : 1, "sha256:x", "");
                case "pull":
                    return Done(1, "", $"Error response from daemon: pull access denied for {a[^1]}");
                case "create":
                    _createdFrom = a[1];
                    return Done(0, "container-1\n", "");
                case "cp":
                    foreach (var (path, content) in Images[_createdFrom!])
                    {
                        string target = Path.Combine(a[2], path);
                        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                        File.WriteAllText(target, content);
                    }
                    return Done(Images[_createdFrom!].Count > 0 ? 0 : 1, "", "");
                case "rm":
                    return Done(0, "", "");
                case "compose" when a.Length > 1 && a[1] == "ps":
                    return Done(0, Ps, "");
                case "compose" when a.Length > 1 && a[1] == "config":
                    return Done(0, Config ?? Effective(call), "");
                case "compose" when a.Contains("up") && a.Contains("-d") && call.WorkingDirectory is { } upIn:
                {
                    // Som up: prosjektets containere og volumer finnes etterpå, merket med prosjektet og mappen.
                    string config = Config ?? Effective(call);
                    string project = ProjectOf(config);
                    if (!Containers.Contains((project, upIn)))
                        Containers.Add((project, upIn));
                    foreach (string volume in RemovableVolumes(config))
                        DockerVolumes.TryAdd(volume, project);
                    return Done(0, "", "");
                }
                case "compose" when a.Contains("down"):
                {
                    _downRan = true;
                    string config = Config ?? Effective(call);
                    Containers.RemoveAll(c => c.Project == ProjectOf(config));
                    if (a.Contains("--volumes"))
                        foreach (string volume in RemovableVolumes(config))
                            if (!InUse.Contains(volume) && DockerVolumes.Remove(volume))
                                VolumesRemoved.Add(volume);
                    return Done(0, "", "");
                }
                case "compose" when a.Length > 1 && a[1] == "exec" && a.Contains("license"):
                    return License;
                case "compose" when a.Contains("cat"):
                    return Done(0, AdminPassword + "\n", "");
                case "ps" when a.FirstOrDefault(x => x.StartsWith("label=com.docker.compose.project.working_dir=", StringComparison.Ordinal)) is { } here:
                    return Done(0, string.Concat(Containers.Where(c => "label=com.docker.compose.project.working_dir=" + c.Folder == here).Select(c => c.Project + "\n")), "");
                case "ps" when a.FirstOrDefault(x => x.StartsWith("label=com.docker.compose.project=", StringComparison.Ordinal)) is { } inProject:
                    return Done(0, Owners + string.Concat(Containers.Where(c => "label=com.docker.compose.project=" + c.Project == inProject).Select(c => c.Folder + "\n")), "");
                case "ps":
                    return Done(0, Owners, "");
                case "volume" when a.FirstOrDefault(x => x.StartsWith("label=com.docker.compose.project=", StringComparison.Ordinal)) is { } label:
                    return Done(0, string.Concat(DockerVolumes.Where(v => "label=com.docker.compose.project=" + v.Value == label).Select(v => v.Key + "\n")), "");
                case "volume":
                    return Done(0, string.Concat(DockerVolumes.Keys.Select(v => v + "\n")), "");
                default:
                    return Done(0, "", "");
            }
        }

        private static DockerResult Done(int exit, string stdout, string stderr) => new(exit, stdout, stderr);

        /// <summary>The volumes of the package's compose.yaml.</summary>
        public static readonly string[] PackageVolumes = { "postgres", "redis", "secrets" };

        // Som Compose 5.8 (prøvd 2026-12-09): -p, så miljøet (kallets eget før prosessens), så .env i mappen, så filens name.
        // Med COMPOSE_FILE kommer volumene fra den filen, men .env i mappen leses fortsatt. Leser .env selv, ikke med koden
        // som testes.
        private string Effective(DockerCall call)
        {
            string? Variable(string name) => call.Environment?.GetValueOrDefault(name) ?? Installation.ProcessVariable(name);
            (string Name, string[] Volumes) file = Variable("COMPOSE_FILE") is { } other && ComposeFiles.TryGetValue(other, out var named)
                ? named : ("queuey", PackageVolumes);
            string project = call.Args.Count > 2 && call.Args[1] == "-p" ? call.Args[2]
                : Variable("COMPOSE_PROJECT_NAME") ?? (call.WorkingDirectory is { } folder ? ProjectInEnv(folder) : null) ?? file.Name;
            string volumes = string.Join(",", file.Volumes.Select(v => $"\"{v}\":{{\"name\":\"{project}_{v}\"}}"));
            return $$"""
                {"name":"{{project}}","services":{"server":{"ports":[{"host_ip":"127.0.0.1","published":"8080"}]},"console":{"ports":[{"host_ip":"127.0.0.1","published":"3000"}] } },
                 "volumes":{ {{volumes}} } }
                """;
        }

        private static string? ProjectInEnv(string folder)
        {
            string env = Path.Combine(folder, ".env");
            if (!File.Exists(env))
                return null;
            return File.ReadAllLines(env).Select(l => l.Trim()).Select(l => l.StartsWith("export ", StringComparison.Ordinal) ? l.Substring(7).TrimStart() : l)
                .Where(l => l.StartsWith("COMPOSE_PROJECT_NAME=", StringComparison.Ordinal))
                .Select(l => l.Substring("COMPOSE_PROJECT_NAME=".Length).Trim()).LastOrDefault(v => v.Length > 0);
        }

        // Som down --volumes: de navngitte volumene som ikke er external; et volum uten name heter <prosjekt>_<nøkkel>.
        private static string ProjectOf(string config)
        {
            using JsonDocument effective = JsonDocument.Parse(config);
            return effective.RootElement.GetProperty("name").GetString()!;
        }

        private static IEnumerable<string> RemovableVolumes(string config)
        {
            using JsonDocument effective = JsonDocument.Parse(config);
            string project = effective.RootElement.GetProperty("name").GetString()!;
            if (!effective.RootElement.TryGetProperty("volumes", out JsonElement volumes))
                return Array.Empty<string>();
            return volumes.EnumerateObject()
                .Where(v => !(v.Value.TryGetProperty("external", out JsonElement external) && external.ValueKind == JsonValueKind.True))
                .Select(v => v.Value.TryGetProperty("name", out JsonElement name) ? name.GetString()! : $"{project}_{v.Name}")
                .ToList();
        }

        // ps, stop, down og logs, med prosjektet gitt med -p eller navngitt i .env.
        private static bool LabelBased(IReadOnlyList<string> args, string folder)
            => args.Count > 3 && args[1] == "-p" ? args[3] is "ps" or "stop" or "down" or "logs"
               : args.Count > 1 && args[1] is "ps" or "stop" or "down" or "logs"
                 && ServerFolder.ReadEnv(Path.Combine(folder, ".env")).ContainsKey("COMPOSE_PROJECT_NAME");

        private static bool MissesAcceptedTerms(string folder)
        {
            string compose = Path.Combine(folder, "compose.yaml"), env = Path.Combine(folder, ".env");
            return File.Exists(compose) && File.ReadAllText(compose).Contains("${QUEUEY_ACCEPT_TERMS:?", StringComparison.Ordinal)
                   && !(File.Exists(env) && ServerFolder.ReadEnv(env).TryGetValue("QUEUEY_ACCEPT_TERMS", out string? accepted) && accepted.Length > 0);
        }
    }
}
