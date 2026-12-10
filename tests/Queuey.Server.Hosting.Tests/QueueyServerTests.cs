using System.Net;
using System.Text;
using Queuey.Client;
using Queuey.Server.Hosting;

namespace Queuey.Server.Hosting.Tests;

/// <summary>
/// <see cref="QueueyServer.EnsureRunningAsync"/> against a Docker and a Keycloak and Queuey that answer from the test. What is
/// under test is what it asks for and what it keeps: the first call makes the installation, the developer and the key; a
/// later call reuses the key; and it never runs another version than the folder holds.
/// </summary>
[Collection(nameof(DockerSeam))]
public sealed class QueueyServerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "queuey-server-hosting-tests", Guid.NewGuid().ToString("N"));
    private readonly string _dir;
    private readonly FakeDocker _docker = new();
    private readonly FakeQueuey _queuey = new();
    private readonly Dictionary<string, string> _environment = new(StringComparer.Ordinal);

    public QueueyServerTests()
    {
        _dir = Path.Combine(_root, "server");
        Directory.CreateDirectory(_root);
        ServerDocker.Runner = _docker.RunAsync;
        QueueyServer.HttpFactory = () => new HttpClient(_queuey, disposeHandler: false);
        Installation.PollInterval = TimeSpan.Zero;
        Installation.ProcessVariable = name => _environment.TryGetValue(name, out string? value) ? value : null;
        FolderLock.LocksDirectory = () => Path.Combine(_root, "locks");
    }

    public void Dispose()
    {
        ServerDocker.Runner = (_, _) => throw new InvalidOperationException("No docker outside a test.");
        Installation.ProcessVariable = Environment.GetEnvironmentVariable;
        QueueyServer.HttpFactory = () => throw new InvalidOperationException("No HTTP outside a test.");
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private QueueyServerOptions Options(string version = "1.0.0") => new(version) { Directory = _dir, ApiPort = 18080, IngressPort = 18081 };

    // Installasjonen som `queuey server init` lager med vilkårene godtatt. EnsureRunningAsync setter ikke opp en ny mappe selv:
    // vilkårene godtas av en person, og en pakke uten dem settes ikke opp (2026-12-08).
    private async Task SetUp(string version = "1.0.0")
        => Assert.True(await Installation.InitAsync(new ServerFolder(_dir), version, new LocalPorts(Api: 18080, Ingress: 18081),
            () => "developer@queuey.localhost", terms => terms == "selfhost-1.0", log: null, CancellationToken.None));

    [Fact]
    public async Task The_first_call_on_an_installation_init_made_creates_the_developer_and_a_key_for_the_workspace()
    {
        await SetUp();
        var lines = new List<string>();
        var options = Options();
        options.Log = lines.Add;

        QueueyServerConnection connection = await QueueyServer.EnsureRunningAsync(options);

        Assert.Equal(new Uri("http://127.0.0.1:18080"), connection.ApiBase);
        Assert.Equal(new Uri("http://127.0.0.1:18081"), connection.IngressBase);
        Assert.Equal("ten_local", connection.TenantPublicId);
        Assert.Equal("lic_own", connection.LicensePublicId);
        Assert.Equal("qak_minted.secret", connection.ApiKey);
        Assert.Contains("compose up -d", _docker.Calls);
        Assert.Contains(_docker.Calls, c => c.Contains("bootstrap-admin", StringComparison.Ordinal));
        Assert.Contains("POST /licenses/lic_own/apikeys/starter", _queuey.Calls);
        Assert.Contains(lines, l => l.Contains("Starting Queuey 1.0.0", StringComparison.Ordinal));

        string kept = Path.Combine(_dir, "app-key.json");
        Assert.Contains("qak_minted.secret", File.ReadAllText(kept));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(kept));
        Assert.DoesNotContain("qak_minted", connection.ToString());
    }

    [Fact]
    public async Task A_later_call_starts_the_same_installation_and_reuses_the_key()
    {
        await SetUp();
        await QueueyServer.EnsureRunningAsync(Options());
        _docker.Calls.Clear();
        _queuey.Calls.Clear();

        QueueyServerConnection again = await QueueyServer.EnsureRunningAsync(Options());

        Assert.Equal("qak_minted.secret", again.ApiKey);
        Assert.DoesNotContain(_queuey.Calls, c => c.Contains("apikeys", StringComparison.Ordinal));
        // Nøkkelen prøves med seg selv, uten innlogging: et valgt passord står ikke på disk.
        Assert.DoesNotContain(_queuey.Calls, c => c.EndsWith("/openid-connect/token", StringComparison.Ordinal));
        Assert.Equal("qak_minted.secret", Assert.Single(_queuey.KeysSent));
        // Nøkkelen gjelder ett arbeidsområde, så den prøves der: GET /tenants spør om hele lisensen og gir den alltid 403.
        Assert.Contains("GET /tenants/ten_local/queues", _queuey.Calls);
        Assert.DoesNotContain("GET /tenants", _queuey.Calls);
        Assert.DoesNotContain(_docker.Calls, c => c.StartsWith("create", StringComparison.Ordinal) || c.Contains("bootstrap-admin", StringComparison.Ordinal));
        Assert.Contains("compose up -d", _docker.Calls);
    }

    [Fact]
    public async Task It_never_runs_another_version_than_the_folder_holds()
    {
        await SetUp();
        await QueueyServer.EnsureRunningAsync(Options());
        _docker.Calls.Clear();

        var refused = await Assert.ThrowsAsync<QueueyConfigurationException>(() => QueueyServer.EnsureRunningAsync(Options("1.1.0")));

        Assert.Contains("runs Queuey 1.0.0, not 1.1.0", refused.Message);
        Assert.Contains("queuey server upgrade --version 1.1.0", refused.SuggestedAction);
        Assert.DoesNotContain("compose up -d", _docker.Calls);
    }

    // Security review 2026-12-08, andre runde: med et annet prosjekt fra skallet ville up laget containere i det prosjektet og
    // montert dets volumer. En mappe init har laget, startes ikke da.
    [Fact]
    public async Task An_installation_init_made_is_not_started_when_the_environment_names_another_compose_project()
    {
        await SetUp();
        _environment["COMPOSE_PROJECT_NAME"] = "myapp";

        var refused = await Assert.ThrowsAsync<QueueyConfigurationException>(() => QueueyServer.EnsureRunningAsync(Options()));

        Assert.Equal($"Docker Compose reads the installation in {_dir} as the project 'myapp', but its .env names " +
                     $"'{ServerFolder.ProjectNameFor(_dir)}', so starting it could use another project's containers and volumes. " +
                     "Nothing was started or changed.", refused.Message);
        Assert.DoesNotContain("compose up -d", _docker.Calls);
    }

    // Vilkårene (2026-12-07) godtas av en person, og her spør ingen: en versjon som krever dem, settes opp med queuey server
    // init, og mappen blir ikke laget halvveis.
    [Fact]
    public async Task A_version_that_requires_the_terms_is_not_set_up_here_and_nothing_is_written()
    {
        _docker.Terms = "selfhost-1.0";

        var refused = await Assert.ThrowsAsync<QueueyConfigurationException>(() => QueueyServer.EnsureRunningAsync(Options("1.2.0")));

        Assert.Equal("Queuey Self-Hosted License Terms (selfhost-1.0) have not been accepted, and Queuey 1.2.0 requires them. " +
                     "This startup path cannot collect acceptance, so Queuey was not set up and no server was started.", refused.Message);
        Assert.Equal("Read them at https://queuey.ai/legal/self-hosted, then run queuey server init --version 1.2.0 once, which asks, " +
                     "and start again.", refused.SuggestedAction);
        Assert.False(Directory.Exists(_dir));
        Assert.DoesNotContain("compose up -d", _docker.Calls);
    }

    [Fact]
    public async Task A_version_from_before_the_terms_is_not_set_up_here_and_nothing_is_written()
    {
        _docker.Terms = null;

        var refused = await Assert.ThrowsAsync<QueueyConfigurationException>(() => QueueyServer.EnsureRunningAsync(Options("1.0.0")));

        Assert.Equal("Queuey 1.0.0 cannot be set up as a new installation: it was released before the Queuey Self-Hosted License Terms. " +
                     "Use version 1.0.1 or later. Queuey was not set up.", refused.Message);
        Assert.False(Directory.Exists(_dir));
        Assert.DoesNotContain(_docker.Calls, c => c.StartsWith("compose", StringComparison.Ordinal) && c != "compose version --short");
    }

    // En mappe en eldre CLI satte opp fra en pakke uten terms-version, startes som før.
    [Fact]
    public async Task An_installation_from_before_the_terms_still_starts_here()
    {
        await SetUp();
        File.Delete(Path.Combine(_dir, "terms-version"));
        string envFile = Path.Combine(_dir, ".env");
        File.WriteAllLines(envFile, File.ReadAllLines(envFile).Where(l => !l.Contains("QUEUEY_ACCEPT_TERMS", StringComparison.Ordinal)));

        QueueyServerConnection connection = await QueueyServer.EnsureRunningAsync(Options());

        Assert.Equal("qak_minted.secret", connection.ApiKey);
        Assert.Contains("compose up -d", _docker.Calls);
    }

    // Tekst c: uten den godtatte versjonen kalles ikke Compose, så det som kjører, står som det står.
    [Theory]
    [InlineData(null)]
    [InlineData("selfhost-0.9")]
    public async Task An_installation_without_the_accepted_version_is_not_started_and_no_compose_command_runs(string? acceptance)
    {
        await SetUp();
        string envFile = Path.Combine(_dir, ".env");
        File.WriteAllLines(envFile, File.ReadAllLines(envFile)
            .Where(l => acceptance is not null || !l.StartsWith("QUEUEY_ACCEPT_TERMS=", StringComparison.Ordinal))
            .Select(l => l.StartsWith("QUEUEY_ACCEPT_TERMS=", StringComparison.Ordinal) ? "QUEUEY_ACCEPT_TERMS=" + acceptance : l));
        _docker.Calls.Clear();

        var refused = await Assert.ThrowsAsync<QueueyConfigurationException>(() => QueueyServer.EnsureRunningAsync(Options()));

        Assert.Equal($"Queuey Self-Hosted License Terms (selfhost-1.0) have not been accepted for the installation in {_dir}, so the docker " +
                     "compose command was not run. Services that were already running are unchanged.", refused.Message);
        Assert.Equal($"Read the terms at https://queuey.ai/legal/self-hosted, then set QUEUEY_ACCEPT_TERMS=selfhost-1.0 in {Path.Combine(_dir, ".env")} " +
                     "and run the command again.", refused.SuggestedAction);
        Assert.DoesNotContain(_docker.Calls, c => c.StartsWith("compose", StringComparison.Ordinal) && c != "compose version --short");
    }

    // Compose bruker QUEUEY_ACCEPT_TERMS fra prosessens miljø før .env, også i en AppHost.
    [Fact]
    public async Task An_installation_is_not_started_when_the_environment_has_another_acceptance()
    {
        await SetUp();
        _environment["QUEUEY_ACCEPT_TERMS"] = "selfhost-0.9";
        _docker.Calls.Clear();

        var refused = await Assert.ThrowsAsync<QueueyConfigurationException>(() => QueueyServer.EnsureRunningAsync(Options()));

        Assert.StartsWith("QUEUEY_ACCEPT_TERMS in the environment this command runs in is not selfhost-1.0", refused.Message);
        Assert.DoesNotContain(_docker.Calls, c => c.StartsWith("compose", StringComparison.Ordinal) && c != "compose version --short");
    }

    [Fact]
    public async Task An_installation_set_up_with_the_terms_accepted_is_started_here()
    {
        _docker.Terms = "selfhost-1.0";
        var folder = new ServerFolder(_dir);
        Assert.True(await Installation.InitAsync(folder, "1.2.0", new LocalPorts(Api: 18080, Ingress: 18081), () => "developer@queuey.localhost",
            terms => terms == "selfhost-1.0", log: null, CancellationToken.None));

        QueueyServerConnection connection = await QueueyServer.EnsureRunningAsync(Options("1.2.0"));

        Assert.Equal("selfhost-1.0", folder.AcceptedTerms);
        Assert.Equal("selfhost-1.0", folder.TermsVersion);
        Assert.Equal("qak_minted.secret", connection.ApiKey);
    }

    [Theory]
    [InlineData("latest")]
    [InlineData("1")]
    public async Task Only_a_pinned_version_is_taken_and_nothing_runs_before_that_is_checked(string version)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => QueueyServer.EnsureRunningAsync(Options(version)));

        Assert.Empty(_docker.Calls);
    }

    [Fact]
    public async Task A_folder_set_up_by_hand_gets_no_developer_and_no_key()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "compose.yaml"), "name: queuey");
        File.WriteAllText(Path.Combine(_dir, ".env"), "QUEUEY_VERSION=1.0.0\n");

        var refused = await Assert.ThrowsAsync<QueueyConfigurationException>(() => QueueyServer.EnsureRunningAsync(Options()));

        Assert.Contains("set up by hand", refused.Message);
        Assert.Empty(_queuey.Calls);
    }

    [Fact]
    public async Task Two_processes_starting_at_once_create_the_developer_and_the_key_once()
    {
        await SetUp();
        _queuey.Delay = TimeSpan.FromMilliseconds(50);

        QueueyServerConnection[] both = await Task.WhenAll(
            Task.Run(() => QueueyServer.EnsureRunningAsync(Options())), Task.Run(() => QueueyServer.EnsureRunningAsync(Options())));

        Assert.Equal(both[0].ApiKey, both[1].ApiKey);
        Assert.Single(_queuey.Calls, c => c == "POST /admin/realms/queuey/users");
        Assert.Single(_queuey.Calls, c => c == "POST /licenses/lic_own/apikeys/starter");
    }

    [Fact]
    public async Task The_app_keeps_its_workspace_when_the_developer_makes_another_that_lists_first()
    {
        await SetUp();
        _queuey.Tenants = """[{"publicId":"ten_b","displayName":"Other"},{"publicId":"ten_a","displayName":"Local"}]""";
        QueueyServerConnection first = await QueueyServer.EnsureRunningAsync(Options());
        _queuey.Tenants = """[{"publicId":"ten_c","displayName":"Newer"},{"publicId":"ten_a","displayName":"Local"}]""";
        _queuey.Calls.Clear();

        QueueyServerConnection again = await QueueyServer.EnsureRunningAsync(Options());

        Assert.Equal("ten_a", first.TenantPublicId);
        Assert.Equal("ten_a", again.TenantPublicId);
        Assert.DoesNotContain(_queuey.Calls, c => c.Contains("apikeys", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_relative_directory_is_refused_before_anything_runs()
    {
        var options = new QueueyServerOptions("1.0.0") { Directory = ".queuey" };

        await Assert.ThrowsAsync<ArgumentException>(() => QueueyServer.EnsureRunningAsync(options));

        Assert.Empty(_docker.Calls);
    }

    [Fact]
    public async Task A_folder_others_may_write_in_does_not_start()
    {
        await SetUp();
        if (OperatingSystem.IsWindows()) return;
        await QueueyServer.EnsureRunningAsync(Options());
        File.SetUnixFileMode(_dir, (UnixFileMode)Convert.ToInt32("777", 8));
        _docker.Calls.Clear();

        var refused = await Assert.ThrowsAsync<QueueyConfigurationException>(() => QueueyServer.EnsureRunningAsync(Options()));

        Assert.Contains("Others than you may write", refused.Message);
        Assert.DoesNotContain("compose up -d", _docker.Calls);
    }

    [Fact]
    public async Task A_key_that_is_refused_later_is_replaced_by_signing_in_with_the_kept_password()
    {
        await SetUp();
        await QueueyServer.EnsureRunningAsync(Options());
        _queuey.RejectsKey = true;
        _queuey.Minted = SecondKey;
        _queuey.Calls.Clear();

        var lines = new List<string>();
        var options = Options();
        options.Log = lines.Add;
        QueueyServerConnection again = await QueueyServer.EnsureRunningAsync(options);

        Assert.Equal(SecondKey, again.ApiKey);
        Assert.Contains("The API refused the installation's key, so a new one was made. If the old key is still listed in the console " +
                        "(http://127.0.0.1:3000), revoke it there.", lines);
        Assert.Contains("POST /realms/queuey/protocol/openid-connect/token", _queuey.Calls);
        Assert.Contains("POST /licenses/lic_own/apikeys/starter", _queuey.Calls);
        Assert.Contains(SecondKey, File.ReadAllText(Path.Combine(_dir, "app-key.json")));
    }

    // 2026-12-05: 403 betyr at nøkkelen er kjent og innskrenket i konsollet. En ny, bred nøkkel ville gått
    // rundt det valget, så den beholdes, og kallet sier hva personen gjør.
    [Fact]
    public async Task A_key_someone_narrowed_is_kept_and_the_call_says_what_to_do()
    {
        await SetUp();
        await QueueyServer.EnsureRunningAsync(Options());
        string file = Path.Combine(_dir, "app-key.json");
        string before = File.ReadAllText(file);
        _queuey.NarrowsKey = true;
        _queuey.Calls.Clear();

        var refused = await Assert.ThrowsAsync<QueueyConfigurationException>(() => QueueyServer.EnsureRunningAsync(Options()));

        Assert.Contains("may no longer read the queues of workspace ten_local (the API answered 403), so it is kept as it is", refused.Message);
        Assert.Equal($"Delete {file} for a new key at the next start; the old one works until it is revoked in the console " +
                     "(http://127.0.0.1:3000). To keep this key instead, give it its rights back through the API: the console does not " +
                     "change a key's rights.", refused.SuggestedAction);
        Assert.Equal(before, File.ReadAllText(file));
        Assert.DoesNotContain(_queuey.Calls, c => c.Contains("apikeys", StringComparison.Ordinal) || c.Contains("openid-connect", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_key_whose_workspace_is_gone_is_replaced()
    {
        await SetUp();
        await QueueyServer.EnsureRunningAsync(Options());
        _queuey.Tenants = """[{"publicId":"ten_new","displayName":"Local"}]""";
        _queuey.Minted = SecondKey;
        _queuey.Calls.Clear();

        QueueyServerConnection again = await QueueyServer.EnsureRunningAsync(Options());

        Assert.Contains("GET /tenants/ten_local/queues", _queuey.Calls);
        Assert.Equal(SecondKey, again.ApiKey);
        Assert.Equal("ten_new", again.TenantPublicId);
    }

    [Fact]
    public async Task A_refused_key_with_a_chosen_password_fails_and_says_what_to_do_without_asking()
    {
        await SetUp();
        await QueueyServer.EnsureRunningAsync(Options());
        // Som etter en første start i en terminal der personen valgte passordet: fila har ikke passordet.
        File.WriteAllText(Path.Combine(_dir, "developer.json"), """{"email":"developer@queuey.localhost","subject":"kc-1"}""");
        _queuey.RejectsKey = true;
        _queuey.Calls.Clear();

        var refused = await Assert.ThrowsAsync<QueueyConfigurationException>(() => QueueyServer.EnsureRunningAsync(Options()));

        Assert.Contains("no longer works", refused.Message);
        Assert.Contains("is not kept", refused.Message);
        Assert.Contains("queuey login --api-base http://127.0.0.1:18080", refused.SuggestedAction);
        Assert.Contains("make a key in the console", refused.SuggestedAction);
        Assert.DoesNotContain(_queuey.Calls, c => c.Contains("apikeys", StringComparison.Ordinal) || c.Contains("queuey/protocol", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_chosen_password_is_never_written_and_a_refused_one_is_asked_for_again_with_keycloaks_reason()
    {
        var folder = new ServerFolder(_dir);
        Directory.CreateDirectory(_dir);
        folder.WriteState(new ServerState("1.0.0", new LocalPorts(Api: 18080, Ingress: 18081), Array.Empty<string>(), "me@example.test"));
        _queuey.RefusedPasswords.Add("short");
        var reasons = new List<string?>();
        var answers = new Queue<string>(new[] { "short", "Long-enough-1" });
        using var http = new HttpClient(_queuey, disposeHandler: false);

        DeveloperRecord developer = await LocalDeveloper.EnsureAsync(folder, "me@example.test", http, CancellationToken.None, why =>
        {
            reasons.Add(why);
            return answers.Dequeue();
        });

        Assert.Equal(new[] { null, "Keycloak refused the password: Password policy not met" }, reasons);
        Assert.Equal("Long-enough-1", developer.Password);
        Assert.True(developer.PasswordChosen);
        string file = File.ReadAllText(Path.Combine(_dir, "developer.json"));
        Assert.DoesNotContain("Long-enough-1", file);
        Assert.DoesNotContain("password", file);
        DeveloperRecord read = LocalDeveloper.Read(folder)!;
        Assert.Null(read.Password);
        Assert.True(read.PasswordChosen);
    }

    [Fact]
    public async Task A_generated_password_is_kept_and_the_record_says_it_was_not_chosen()
    {
        await SetUp();
        await QueueyServer.EnsureRunningAsync(Options());

        DeveloperRecord read = LocalDeveloper.Read(new ServerFolder(_dir))!;

        Assert.Equal(32, read.Password!.Length);
        Assert.False(read.PasswordChosen);
    }

    [Fact]
    public void Neither_the_key_nor_the_password_is_in_what_the_records_print()
    {
        Assert.DoesNotContain("qak_secret", new AppKeyRecord("qak_secret.s", "ten_1", "lic_1").ToString());
        Assert.DoesNotContain("pw-secret", new DeveloperRecord("d@x", "pw-secret", "sub").ToString());
    }

    [Fact]
    public void An_app_in_a_container_reaches_this_machine_as_host_docker_internal()
    {
        var connection = new QueueyServerConnection("/x", "1.0.0", new LocalPorts(Api: 18080, Ingress: 18081), "d@x",
            new AppKeyRecord("qak_k.s", "ten_1", "lic_1"));

        var host = connection.ToEnvironment();
        var container = connection.ToEnvironment(fromContainer: true);

        Assert.Equal("http://127.0.0.1:18080", host[QueueyEnvironmentVariables.ApiBase]);
        Assert.Equal("http://host.docker.internal:18081", container[QueueyEnvironmentVariables.IngressBase]);
        Assert.Equal("qak_k.s", container[QueueyEnvironmentVariables.ApiKey]);
        Assert.Equal("ten_1", container[QueueyEnvironmentVariables.Tenant]);
        Assert.Equal("lic_1", container[QueueyEnvironmentVariables.License]);
    }

    // Liksomnøkkelen settes sammen av to deler, så en hemmelighetsskanner ikke tar den for ekte.
    private static readonly string SecondKey = "qak_second." + "secret";

    /// <summary>Keycloak and the API of a local installation, the way the first call meets them.</summary>
    private sealed class FakeQueuey : HttpMessageHandler
    {
        public List<string> Calls { get; } = new();
        public string Tenants { get; set; } = """[{"publicId":"ten_local","displayName":"Local","queues":[]}]""";
        public TimeSpan Delay { get; set; }

        /// <summary>The key the next mint answers with.</summary>
        public string Minted { get; set; } = "qak_minted.secret";

        /// <summary>Whether a call with <c>X-Api-Key</c> is refused (401), as for a revoked key.</summary>
        public bool RejectsKey { get; set; }

        /// <summary>Whether a call with <c>X-Api-Key</c> is forbidden (403), as for a key someone narrowed.</summary>
        public bool NarrowsKey { get; set; }

        /// <summary>The passwords Keycloak's password policy refuses.</summary>
        public HashSet<string> RefusedPasswords { get; } = new(StringComparer.Ordinal);

        /// <summary>The <c>X-Api-Key</c> each call that had one sent.</summary>
        public List<string> KeysSent { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Delay > TimeSpan.Zero) await Task.Delay(Delay, ct);
            return Answer(request);
        }

        private HttpResponseMessage Answer(HttpRequestMessage request)
        {
            string key = $"{request.Method} {request.RequestUri!.AbsolutePath}";
            lock (Calls) Calls.Add(key);
            HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK)
                => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

            if (request.Headers.TryGetValues("X-Api-Key", out var sent))
            {
                lock (KeysSent) KeysSent.Add(sent.Single());
                // En nøkkel går alene: med et token hopper API-et over den, og lisensen er nøkkelens egen.
                if (request.Headers.Authorization is not null || request.Headers.Contains("X-License-PublicId"))
                    throw new InvalidOperationException($"{key} sent the key with a token or a license header");
                if (RejectsKey)
                    return Json("""{"error":{"code":"api_key_invalid","message":"The key is not valid."}}""", HttpStatusCode.Unauthorized);
                if (NarrowsKey)
                    return Json("""{"error":{"code":"forbidden","message":"Forbidden."}}""", HttpStatusCode.Forbidden);
                // Som API-et: en nøkkel for ett arbeidsområde får 403 på ruter som spør om hele lisensen.
                if (key == "GET /tenants")
                    return Json("""{"error":{"code":"forbidden","message":"Forbidden."}}""", HttpStatusCode.Forbidden);
                if (key.StartsWith("GET /tenants/", StringComparison.Ordinal) && key.EndsWith("/queues", StringComparison.Ordinal))
                    return Tenants.Contains($"\"{key.Split('/')[2]}\"", StringComparison.Ordinal)
                        ? Json("[]")
                        : new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            if (key == "POST /admin/realms/queuey/users"
                && RefusedPasswords.Any(p => request.Content!.ReadAsStringAsync().Result.Contains($"\"value\":\"{p}\"", StringComparison.Ordinal)))
                return Json("""{"errorMessage":"Password policy not met"}""", HttpStatusCode.BadRequest);

            if (key.EndsWith("/openid-connect/token", StringComparison.Ordinal)) return (Json("""{"access_token":"t"}"""));
            if (key == "POST /admin/realms/queuey/users")
            {
                var created = new HttpResponseMessage(HttpStatusCode.Created);
                created.Headers.Location = new Uri("http://127.0.0.1:8082/admin/realms/queuey/users/kc-1");
                return created;
            }
            if (key == "POST /admin/realms/queuey/clients") return new HttpResponseMessage(HttpStatusCode.Created);
            if (key == "GET /auth/me") return (Json("""{"licenses":[{"licensePublicId":"lic_own","role":"Owner","accessSource":"direct"}]}"""));
            if (key == "GET /tenants") return Json(Tenants);
            if (key == "POST /licenses/lic_own/apikeys/starter") return Json($$"""{"apiKey":"{{Minted}}"}""");
            throw new InvalidOperationException($"Unexpected {key}");
        }
    }
}

/// <summary>The Docker seam is static, so the classes that set it run one at a time.</summary>
[CollectionDefinition(nameof(DockerSeam), DisableParallelization = true)]
public sealed class DockerSeam;

/// <summary>Docker as the hosting library uses it, answering for one healthy installation of 1.0.0.</summary>
internal sealed class FakeDocker
{
    public List<string> Calls { get; } = new();

    /// <summary>The version of the terms the package requires (its terms-version file); null for a package without the file.</summary>
    public string? Terms { get; set; } = "selfhost-1.0";

    public Task<DockerResult> RunAsync(DockerCall call, CancellationToken ct)
    {
        string line = string.Join(" ", call.Args);
        lock (Calls) Calls.Add(line);
        string[] a = call.Args.ToArray();
        DockerResult Done(int exit = 0, string stdout = "") => new(exit, stdout, "");
        return Task.FromResult(a[0] switch
        {
            "image" => Done(),
            "create" => Done(stdout: "container-1\n"),
            "cp" => Write(a[2]),
            "compose" when a[1] == "config" => Done(stdout: $$"""{"name":"{{Project(call)}}","services":{"server":{"ports":[{"host_ip":"127.0.0.1","published":"18080"}]} } }"""),
            "compose" when a[1] == "ps" => Done(stdout: """{"Service":"server","State":"running","Health":"healthy","ExitCode":0}"""),
            "compose" when a.Contains("cat") => Done(stdout: "admin-pw\n"),
            _ => Done(),
        });

        // Som Compose: COMPOSE_PROJECT_NAME i miljøet, så i mappens .env, så pakkens name.
        static string Project(DockerCall call)
        {
            if (Installation.ProcessVariable("COMPOSE_PROJECT_NAME") is { Length: > 0 } inherited)
                return inherited;
            string env = Path.Combine(call.WorkingDirectory ?? "", ".env");
            return (File.Exists(env) ? File.ReadAllLines(env) : Array.Empty<string>())
                .Where(l => l.StartsWith("COMPOSE_PROJECT_NAME=", StringComparison.Ordinal))
                .Select(l => l.Substring("COMPOSE_PROJECT_NAME=".Length)).LastOrDefault() ?? "queuey";
        }

        DockerResult Write(string target)
        {
            File.WriteAllText(Path.Combine(target, "compose.yaml"), "name: queuey");
            File.WriteAllText(Path.Combine(target, ".env.example"), "QUEUEY_VERSION=");
            if (Terms is not null)
                File.WriteAllText(Path.Combine(target, "terms-version"), Terms + "\n");
            return new DockerResult(0, "", "");
        }
    }
}
