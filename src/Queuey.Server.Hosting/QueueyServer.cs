using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Queuey.Client;

namespace Queuey.Server.Hosting;

/// <summary>How <see cref="QueueyServer.EnsureRunningAsync"/> runs a local Queuey.</summary>
public sealed class QueueyServerOptions
{
    /// <param name="version">The Queuey version, pinned, such as <c>1.0.0</c>. Never <c>latest</c>: an installation runs the
    /// version it was made with until it is upgraded with <c>queuey server upgrade</c>.</param>
    public QueueyServerOptions(string version) => Version = version ?? throw new ArgumentNullException(nameof(version));

    /// <summary>The Queuey version the installation runs.</summary>
    public string Version { get; }

    /// <summary>
    /// The installation folder. Unset, it is <c>QUEUEY_SERVER_DIR</c>, else <c>~/.queuey/server</c>: the same installation
    /// <c>queuey server</c> uses.
    /// </summary>
    public string? Directory { get; set; }

    /// <summary>The console's port on 127.0.0.1, when the installation is made. Default 3000.</summary>
    public int ConsolePort { get; set; } = 3000;

    /// <summary>The API's port on 127.0.0.1, when the installation is made. Default 8080.</summary>
    public int ApiPort { get; set; } = 8080;

    /// <summary>The ingress's port on 127.0.0.1, when the installation is made. Default 8081.</summary>
    public int IngressPort { get; set; } = 8081;

    /// <summary>The bundled Keycloak's port on 127.0.0.1, when the installation is made. Default 8082.</summary>
    public int IdpPort { get; set; } = 8082;

    /// <summary>The email the developer signs in to the console with, when the installation is made.</summary>
    public string DeveloperEmail { get; set; } = LocalDeveloper.DefaultEmail;

    /// <summary>How long to wait for every service to be healthy. Default four minutes; the first start pulls and migrates.</summary>
    public TimeSpan StartTimeout { get; set; } = TimeSpan.FromMinutes(4);

    /// <summary>Progress lines, such as Docker Compose's, for a log. Null writes nothing.</summary>
    public Action<string>? Log { get; set; }
}

/// <summary>
/// A running local Queuey and what an app needs to use it with Queuey.Client: the addresses, the workspace, and an API key
/// that may publish to that workspace and administer its queues and streams.
/// </summary>
public sealed class QueueyServerConnection
{
    internal QueueyServerConnection(string directory, string version, LocalPorts ports, string developerEmail, AppKeyRecord key)
    {
        Directory = directory;
        Version = version;
        ConsoleUrl = new Uri(ports.ConsoleUrl);
        ApiBase = new Uri(ports.ApiUrl);
        IngressBase = new Uri(ports.IngressUrl);
        DeveloperEmail = developerEmail;
        TenantPublicId = key.Tenant;
        LicensePublicId = key.License;
        ApiKey = key.ApiKey;
    }

    /// <summary>The installation folder.</summary>
    public string Directory { get; }

    /// <summary>The Queuey version it runs.</summary>
    public string Version { get; }

    /// <summary>The console, for a browser on this machine.</summary>
    public Uri ConsoleUrl { get; }

    /// <summary>The API, from this machine.</summary>
    public Uri ApiBase { get; }

    /// <summary>The ingress, from this machine.</summary>
    public Uri IngressBase { get; }

    /// <summary>
    /// Who signs in to the console. The password is in <c>developer.json</c> in the folder, unless the person chose it at
    /// the first <c>queuey server start</c>.
    /// </summary>
    public string DeveloperEmail { get; }

    /// <summary>The developer's workspace (<c>ten_…</c>).</summary>
    public string TenantPublicId { get; }

    /// <summary>The developer's account (<c>lic_…</c>).</summary>
    public string LicensePublicId { get; }

    /// <summary>A key for the workspace, made once and kept in the folder (readable by the user only).</summary>
    public string ApiKey { get; }

    /// <summary>
    /// The environment variables Queuey.Client reads: <c>QUEUEY_API_BASE</c>, <c>QUEUEY_INGRESS_BASE</c>,
    /// <c>QUEUEY_API_KEY</c>, <c>QUEUEY_TENANT</c> and <c>QUEUEY_LICENSE</c>.
    /// </summary>
    /// <param name="fromContainer">
    /// True for an app in a container, which reaches this machine as <c>host.docker.internal</c> instead of 127.0.0.1. Docker
    /// Desktop forwards that to the ports on 127.0.0.1; on a Linux host it does not, since they listen on loopback only.
    /// </param>
    public IReadOnlyDictionary<string, string> ToEnvironment(bool fromContainer = false) => new Dictionary<string, string>
    {
        [QueueyEnvironmentVariables.ApiBase] = Host(ApiBase, fromContainer),
        [QueueyEnvironmentVariables.IngressBase] = Host(IngressBase, fromContainer),
        [QueueyEnvironmentVariables.ApiKey] = ApiKey,
        [QueueyEnvironmentVariables.Tenant] = TenantPublicId,
        [QueueyEnvironmentVariables.License] = LicensePublicId,
    };

    private static string Host(Uri address, bool fromContainer)
        => (fromContainer ? new UriBuilder(address) { Host = "host.docker.internal" }.Uri : address).ToString().TrimEnd('/');

    /// <summary>The addresses and the workspace, never the key.</summary>
    public override string ToString() => $"Queuey {Version} at {ApiBase} (ingress {IngressBase}, console {ConsoleUrl}), workspace {TenantPublicId}";
}

/// <summary>
/// Starts a self-hosted Queuey on this machine for local development, with Docker Compose, from Queuey's pinned server
/// image. It is the installation <c>queuey server</c> makes and runs, with the same folder and defaults.
/// </summary>
public static class QueueyServer
{
    /// <summary>
    /// Makes sure the local Queuey runs, and returns what an app needs to use it. The first call makes the installation (in
    /// a new or empty folder), creates the developer, their account and workspace, and a key; later calls start it if it is
    /// stopped and return the same. Idempotent, and safe to call from two processes at once.
    /// </summary>
    /// <exception cref="QueueyConfigurationException">Docker is missing, the installation's key was narrowed
    /// (it is kept, and the message says what to do), the folder holds another version or another
    /// installation, or the installation is no longer one for this machine only.</exception>
    /// <exception cref="QueueyException">It did not start, or did not get healthy in time.</exception>
    public static async Task<QueueyServerConnection> EnsureRunningAsync(QueueyServerOptions options, CancellationToken cancellationToken = default)
    {
        if (options is null) throw new ArgumentNullException(nameof(options));
        if (!ServerFolder.IsPinnedVersion(options.Version))
            throw new ArgumentException($"The version must be pinned, such as 1.0.0 or 1.0.0-rc.1; got '{options.Version}'.", nameof(options));

        // En relativ sti ville havnet i prosessens arbeidsmappe, ofte et repo, med passord og nøkkel (security review av 4.9).
        if (options.Directory is { Length: > 0 } chosen && !Path.IsPathRooted(chosen))
            throw new ArgumentException($"The directory must be an absolute path; got '{chosen}'.", nameof(options));

        await ServerDocker.RequireComposeAsync(cancellationToken);
        ServerFolder folder = ServerFolder.Resolve(options.Directory, Environment.GetEnvironmentVariable);

        using FolderLock _ = await FolderLock.TakeAsync(folder, options.Log, cancellationToken);
        if (!folder.HasPackage)
        {
            var ports = new LocalPorts(options.ConsolePort, options.ApiPort, options.IngressPort, options.IdpPort);
            // Ingen spør om vilkårene her: en versjon som krever dem, settes opp med `queuey server init`, og InitAsync sier det.
            await Installation.InitAsync(folder, options.Version, ports, () => options.DeveloperEmail, acceptTerms: null, options.Log, cancellationToken);
        }
        else if (folder.Version != options.Version)
        {
            throw new QueueyConfigurationException(
                $"The installation in {folder.Path} runs Queuey {folder.Version}, not {options.Version}. Nothing was started.")
            {
                SuggestedAction = $"Upgrade it with `queuey server upgrade --version {options.Version}` (it takes a backup first), " +
                                  $"or ask for {folder.Version}.",
            };
        }

        if (folder.State is not { } state)
            throw new QueueyConfigurationException(
                $"The installation in {folder.Path} was set up by hand, so there is no developer to make a key with.")
            {
                SuggestedAction = "Use a folder `queuey server init` made, or a new one.",
            };

        await Installation.GuardAsync(folder, cancellationToken);
        await Installation.UpAsync(folder, options.Log, cancellationToken);
        await Installation.WaitForHealthyAsync(folder, options.StartTimeout, cancellationToken);

        using HttpClient http = HttpFactory();
        DeveloperRecord developer = await LocalDeveloper.EnsureAsync(folder, state.DeveloperEmail, http, cancellationToken);
        AppKeyRecord key = await AppKey.EnsureAsync(folder, developer, http, cancellationToken, log: options.Log);
        return new QueueyServerConnection(folder.Path, state.Version, state.Ports, developer.Email, key);
    }

    /// <summary>The HTTP client to Keycloak and the API. A seam: the tests answer the calls themselves.</summary>
    internal static Func<HttpClient> HttpFactory { get; set; } = () => new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
}

/// <summary>The key an app gets, kept in <c>app-key.json</c> in the folder (readable by the user only).</summary>
internal sealed record AppKeyRecord(string ApiKey, string Tenant, string License)
{
    /// <summary>The workspace and account, never the key.</summary>
    public override string ToString() => $"key for {Tenant} ({License})";

    /// <summary>The key kept in the folder, or null.</summary>
    public static AppKeyRecord? Read(ServerFolder folder)
    {
        string path = folder.File(ServerFolder.AppKeyFile);
        return File.Exists(path) ? JsonSerializer.Deserialize<AppKeyRecord>(File.ReadAllText(path), Text.Json) : null;
    }
}

/// <summary>What the kept key answered when it was tried on its own workspace.</summary>
internal enum KeptKeyState
{
    /// <summary>It works, and is used.</summary>
    Works,

    /// <summary>The API refused it (401): revoked, or never valid. A new one is made.</summary>
    Refused,

    /// <summary>Its workspace is gone (404). A new one is made.</summary>
    WorkspaceGone,

    /// <summary>
    /// The API knows it, and it may no longer list its workspace's queues (403): someone narrowed it through the API. It is
    /// kept as it is, and no new one is made.
    /// </summary>
    Narrowed,
}

/// <summary>
/// The installation's key: the one <see cref="QueueyServer.EnsureRunningAsync"/> gives an app, and
/// <c>queuey server start</c> keeps for the CLI. It is a key for the developer's workspace, made once and reused while it
/// works. A key that is refused, or whose workspace is gone, is replaced: making one signs in as the developer. A key
/// someone narrowed is kept, and nothing replaces it without the person.
/// </summary>
internal static class AppKey
{
    /// <summary>What the installation's key may do, as the CLI and the READMEs say it. One sentence pair, the same everywhere.</summary>
    public const string WhatItMay =
        "It publishes events, changes the workspace's queues, including where they deliver, can listen to them, and manages " +
        "the workspace's streams, packages and integrations. It cannot list or search stored events; commands that do, need " +
        "`queuey login`.";

    /// <summary>
    /// The kept key while it works, else a new one; a narrowed key throws (<see cref="Narrowed"/>). <c>askPassword</c> asks
    /// the person for the password they chose, when a new key is needed and the password is not at hand: it gets why the
    /// previous one did not sign in (null the first time), and returns null to give up. It is null where nobody can answer,
    /// as in an AppHost or a test run; the call then fails and says what to do. <c>log</c> gets a line when a kept key is
    /// replaced.
    /// </summary>
    public static async Task<AppKeyRecord> EnsureAsync(ServerFolder folder, DeveloperRecord developer, HttpClient http, CancellationToken ct,
        Func<string?, string?>? askPassword = null, Action<string>? log = null)
    {
        (AppKeyRecord key, bool narrowed) = await KeepOrMakeAsync(folder, developer, http, ct, askPassword, log);
        return narrowed ? throw Narrowed(folder, key) : key;
    }

    /// <summary>
    /// As <see cref="EnsureAsync"/>, but a narrowed key is returned, with <c>Narrowed</c> true, instead of thrown, for a
    /// caller that goes on without it, as <c>queuey server start</c> does.
    /// </summary>
    public static async Task<(AppKeyRecord Key, bool Narrowed)> KeepOrMakeAsync(ServerFolder folder, DeveloperRecord developer,
        HttpClient http, CancellationToken ct, Func<string?, string?>? askPassword = null, Action<string>? log = null)
    {
        AppKeyRecord? kept = AppKeyRecord.Read(folder);
        // Nøkkelen prøves med seg selv, så en senere start ikke trenger passordet (et valgt passord er ikke lagret).
        KeptKeyState state = kept is null ? KeptKeyState.Refused : await TryAsync(folder.Ports, kept, http, ct);
        if (kept is not null && state is KeptKeyState.Works or KeptKeyState.Narrowed)
            return (kept, state == KeptKeyState.Narrowed);

        (LocalApi api, string tenant) = await SignInAsync(folder, developer, http, kept, askPassword, ct);
        string path = folder.File(ServerFolder.AppKeyFile);

        // Nøkkelen lages med endepunktet apikeys/starter: den gjelder ett arbeidsområde, og gir aldri mer enn utvikleren selv
        // har. En fryst installasjon lager ingen ny; API-et svarer installation_frozen.
        using JsonDocument minted = await api.SendAsync(HttpMethod.Post, $"/licenses/{api.License}/apikeys/starter",
            new { name = "queuey-server-hosting", tenantPublicId = tenant }, ct);
        string? apiKey = minted.RootElement.TryGetProperty("apiKey", out JsonElement value) ? value.GetString() : null;
        if (string.IsNullOrEmpty(apiKey))
            throw new QueueyException($"Queuey did not make a key for the workspace {tenant}.");

        var key = new AppKeyRecord(apiKey!, tenant, api.License!);
        ServerFolder.WritePrivate(path, JsonSerializer.Serialize(key, Text.Json) + "\n");
        if (kept is not null)
            log?.Invoke((state == KeptKeyState.WorkspaceGone
                            ? $"The workspace {kept.Tenant} of the installation's key is gone, so a new key was made for {tenant}."
                            : "The API refused the installation's key, so a new one was made.") +
                        $" If the old key is still listed in the console ({folder.Ports.ConsoleUrl}), revoke it there.");
        return (key, false);
    }

    /// <summary>
    /// What the kept key answers on its own workspace: the API lists the workspace's queues
    /// (<c>GET /tenants/{tenant}/queues</c>) with it. Anything but 401, 403 and 404, such as an API that does not answer,
    /// throws.
    /// </summary>
    // Ruten har arbeidsområdet i seg: nøkkelen gjelder bare det, og API-et svarer 403 til en nøkkel for ett arbeidsområde på
    // ruter som spør om hele lisensen, som GET /tenants (funnet 2026-12-05; fakene svarte 200, så testene så det ikke).
    // 403 her betyr at nøkkelen er kjent og innskrenket (2026-12-05): en ny, bred nøkkel ville gått rundt
    // det personen valgte i konsollet, så den beholdes.
    internal static async Task<KeptKeyState> TryAsync(LocalPorts ports, AppKeyRecord key, HttpClient http, CancellationToken ct)
    {
        try
        {
            (await LocalApi.WithKey(http, ports.ApiUrl, key).GetJsonAsync($"/tenants/{key.Tenant}/queues", ct)).Dispose();
            return KeptKeyState.Works;
        }
        catch (QueueyException ex) when (ex.StatusCode is 401 or 403 or 404)
        {
            return ex.StatusCode switch { 401 => KeptKeyState.Refused, 403 => KeptKeyState.Narrowed, _ => KeptKeyState.WorkspaceGone };
        }
    }

    /// <summary>Why a narrowed key stops the call, and what the person does.</summary>
    public static QueueyConfigurationException Narrowed(ServerFolder folder, AppKeyRecord key)
        => new($"The installation's key in {folder.File(ServerFolder.AppKeyFile)} may no longer read the queues of workspace " +
               $"{key.Tenant} (the API answered 403), so it is kept as it is and no new one is made.")
        {
            SuggestedAction = NarrowedAction(folder),
        };

    /// <summary>What the person does about a narrowed key.</summary>
    public static string NarrowedAction(ServerFolder folder)
        => $"Delete {folder.File(ServerFolder.AppKeyFile)} for a new key at the next start; the old one works until it is revoked in the " +
           $"console ({folder.Ports.ConsoleUrl}). To keep this key instead, give it its rights back through the API: the console does not " +
           "change a key's rights.";

    // Innlogging som utvikleren. Et valgt passord står ikke i developer.json: det spørres om, tre forsøk, eller så feiler kallet
    // med hva personen gjør. Det som skrives inn, holdes bare i minnet.
    private static async Task<(LocalApi Api, string Tenant)> SignInAsync(ServerFolder folder, DeveloperRecord developer, HttpClient http,
        AppKeyRecord? kept, Func<string?, string?>? askPassword, CancellationToken ct)
    {
        string? why = null;
        for (int attempt = 1; ; attempt++)
        {
            DeveloperRecord who = developer;
            if (string.IsNullOrEmpty(developer.Password))
            {
                string? typed = askPassword?.Invoke(why);
                if (string.IsNullOrEmpty(typed))
                    throw PasswordNeeded(folder, developer, kept);
                who = developer with { Password = typed };
            }
            try
            {
                return await LocalWorkspace.OpenAsync(folder.Ports, who, http, kept?.Tenant, ct);
            }
            catch (QueueyException ex) when (ex.ErrorCode == LocalDeveloper.SignInRefusedCode && !ReferenceEquals(who, developer) && attempt < 3)
            {
                why = $"Keycloak did not sign {developer.Email} in with that password.";
            }
        }
    }

    private static QueueyConfigurationException PasswordNeeded(ServerFolder folder, DeveloperRecord developer, AppKeyRecord? kept)
        => new((kept is null
                   ? $"The installation in {folder.Path} has no key yet"
                   : $"The key in {folder.File(ServerFolder.AppKeyFile)} no longer works") +
               $", and a new one is made by signing in as {developer.Email}; the password you chose at the first start is not kept.")
        {
            SuggestedAction = "To get a new key: run `queuey server start` at a terminal (it asks for the password), or make a key in the " +
                              $"console ({folder.Ports.ConsoleUrl}). To use the CLI as yourself without a key: " +
                              $"`queuey login --api-base {folder.Ports.ApiUrl}`.",
        };
}

/// <summary>
/// A lock on one installation across processes, so an AppHost, a test run and the CLI starting at once do not each create
/// the developer, the account or the key. A file in <c>~/.queuey/locks</c> (0700) held open without sharing (flock on
/// Unix); the operating system releases it if the process dies. The file stays: deleting it on close would let a waiting
/// process lock a new file while another holds the old.
/// </summary>
// Security review av 4.9 (2026-11-12): låsen lå ved siden av mappen og ble hoppet over når foreldremappen ikke fantes, og
// CLI-en tok den ikke. I /tmp kunne en annen bruker også lage eller holde fila.
internal sealed class FolderLock : IDisposable
{
    private readonly FileStream _stream;

    private FolderLock(FileStream stream) => _stream = stream;

    /// <summary>The folder the locks are in. A seam: the tests use their own.</summary>
    internal static Func<string> LocksDirectory { get; set; } = () =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".queuey", "locks");

    public static async Task<FolderLock> TakeAsync(ServerFolder folder, Action<string>? log, CancellationToken ct)
    {
        string locks = LocksDirectory();
        if (OperatingSystem.IsWindows())
            System.IO.Directory.CreateDirectory(locks);
        else
        {
            var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(locks)!, mode);
            System.IO.Directory.CreateDirectory(locks, mode);
        }
        string path = Path.Combine(locks, ServerFolder.ProjectNameFor(folder.Path) + ".lock");
        bool said = false;
        while (true)
        {
            try
            {
                return new FolderLock(new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
            }
            catch (IOException)
            {
                if (!said)
                    log?.Invoke($"Waiting for another process that is starting or changing the installation in {folder.Path} …");
                said = true;
                await Task.Delay(500, ct);
            }
        }
    }

    public void Dispose() => _stream.Dispose();
}
