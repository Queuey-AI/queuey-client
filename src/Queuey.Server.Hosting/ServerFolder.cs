using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

using Queuey.Client;

namespace Queuey.Server.Hosting;

/// <summary>
/// The ports a local installation publishes on this machine, and the addresses that follow from them. The addresses are
/// 127.0.0.1, not localhost: the ports listen on IPv4 loopback only, and localhost tries [::1] first, where another program
/// could listen and get the admin password or a token (security review of 4.8, 2026-11-12).
/// </summary>
internal sealed record LocalPorts(int Console = 3000, int Api = 8080, int Ingress = 8081, int Idp = 8082)
{
    [System.Text.Json.Serialization.JsonIgnore] public string ConsoleUrl => $"http://127.0.0.1:{Console}";
    [System.Text.Json.Serialization.JsonIgnore] public string ApiUrl => $"http://127.0.0.1:{Api}";
    [System.Text.Json.Serialization.JsonIgnore] public string IngressUrl => $"http://127.0.0.1:{Ingress}";
    [System.Text.Json.Serialization.JsonIgnore] public string IdpUrl => $"http://127.0.0.1:{Idp}";
}

/// <summary>
/// What <c>queuey server</c> keeps about an installation it made, in <c>.queuey-server.json</c> in the folder: the ports, and
/// which files came from the package, so an upgrade can remove the ones the new version no longer has.
/// </summary>
/// <param name="DeveloperEmail">The email the first person gets, when the first start creates them.</param>
internal sealed record ServerState(string Version, LocalPorts Ports, IReadOnlyList<string> PackageFiles, string DeveloperEmail);

/// <summary>
/// An installation folder: the Compose package from the server image, plus the files that are this installation's own
/// (<c>.env</c>, <c>oidc-client-secret</c>, <c>compose.override.yaml</c>, the license, backups). It is the same folder the
/// package's README describes, so <c>docker compose</c> run by hand in it does what <c>queuey server</c> does.
/// </summary>
internal sealed class ServerFolder
{
    public const string ComposeFile = "compose.yaml";
    public const string EnvFileName = ".env";
    public const string OverrideFile = "compose.override.yaml";
    public const string ClientSecretFile = "oidc-client-secret";
    public const string StateFile = ".queuey-server.json";
    public const string DeveloperFile = "developer.json";
    public const string AppKeyFile = "app-key.json";

    /// <summary>
    /// The package's file with the version of the terms its image requires, such as <c>selfhost-1.0</c>: one line. A package
    /// without it (1.0.0) requires no acceptance.
    /// </summary>
    public const string TermsVersionFile = "terms-version";

    /// <summary>The <c>.env</c> setting that accepts the terms for the installation. Its value is the version accepted.</summary>
    public const string AcceptTermsVariable = "QUEUEY_ACCEPT_TERMS";

    /// <summary>The name of the terms, as the server writes it.</summary>
    public const string TermsName = "Queuey Self-Hosted License Terms";

    /// <summary>Where the terms are.</summary>
    public const string TermsUrl = "https://queuey.ai/legal/self-hosted";

    // Versjons-id-en skrives i .env og vises i terminalen, så den har en fast form: ingen mellomrom, ingen kontrolltegn.
    private static readonly Regex TermsVersionShape = new(@"^[0-9A-Za-z][0-9A-Za-z._-]*$", RegexOptions.CultureInvariant);

    /// <summary>The folder the package sits in inside the server image (Queuey 4.8 and later).</summary>
    public const string PackageInImage = "/app/package";

    // Samme form som scripts/release/server-image.sh godtar: en festet versjon, aldri «latest».
    private static readonly Regex VersionShape = new(@"^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$", RegexOptions.CultureInvariant);

    private static readonly JsonSerializerOptions StateJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public ServerFolder(string path) => Path = System.IO.Path.GetFullPath(path);

    /// <summary>The folder's full path.</summary>
    public string Path { get; }

    /// <summary>The variable that names the installation folder when nothing else does.</summary>
    public const string DirectoryVariable = "QUEUEY_SERVER_DIR";

    /// <summary>
    /// The installation folder: the one chosen, else <c>QUEUEY_SERVER_DIR</c>, else <c>~/.queuey/server</c>. The CLI and the
    /// hosting packages resolve it the same way, so they find the same installation.
    /// </summary>
    public static ServerFolder Resolve(string? chosen, Func<string, string?> env)
    {
        if (string.IsNullOrWhiteSpace(chosen))
            chosen = env(DirectoryVariable);
        if (string.IsNullOrWhiteSpace(chosen))
            chosen = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".queuey", "server");
        return new ServerFolder(chosen!.Trim());
    }

    /// <summary>A file in the folder.</summary>
    public string File(string name) => System.IO.Path.Combine(Path, name);

    /// <summary>Whether the folder holds a Compose package.</summary>
    public bool HasPackage => System.IO.File.Exists(File(ComposeFile));

    /// <summary>Throws when the folder holds no installation, with how to make one.</summary>
    public void RequirePackage()
    {
        if (!HasPackage)
            throw new QueueyConfigurationException($"There is no Queuey installation in {Path}: it has no {ComposeFile}.")
            {
                SuggestedAction = "Make one with `queuey server init`, or point at yours with --dir.",
            };
    }

    /// <summary>The installation's <c>QUEUEY_VERSION</c> from <c>.env</c>, or null.</summary>
    public string? Version
        => System.IO.File.Exists(File(EnvFileName)) && ReadEnv(File(EnvFileName)).TryGetValue("QUEUEY_VERSION", out string? v) && v.Length > 0 ? v : null;

    /// <summary>The version of the terms the installation's package requires, from its <c>terms-version</c>; null when it requires none.</summary>
    public string? TermsVersion => TermsVersionIn(Path);

    /// <summary>
    /// The version of the terms <c>.env</c> accepts (<c>QUEUEY_ACCEPT_TERMS</c>), or null. One pair of surrounding single or
    /// double quotes is not part of it, as Compose reads the line.
    /// </summary>
    // Bare denne verdien leses uten anførselstegn; ReadEnv tolker dem ikke for andre nøkler, og det står. Uten dette spurte
    // upgrade på nytt for QUEUEY_ACCEPT_TERMS="selfhost-1.0", som Compose og serveren godtar.
    public string? AcceptedTerms
        => System.IO.File.Exists(File(EnvFileName)) && ReadEnv(File(EnvFileName)).TryGetValue(AcceptTermsVariable, out string? v)
           && Unquoted(v) is { Length: > 0 } accepted ? accepted : null;

    /// <summary>The Compose project <c>.env</c> names (<c>COMPOSE_PROJECT_NAME</c>), as init writes it; null when it names none.</summary>
    public string? ComposeProjectName => ComposeVariable("COMPOSE_PROJECT_NAME");

    /// <summary>
    /// A variable in <c>.env</c> as Compose reads it: also as <c>export NAME=value</c>, the last line for it counting, and
    /// without one pair of surrounding quotes; null when it is not there or empty.
    /// </summary>
    // Compose godtar export-formen (prøvd mot Compose 5.8, 2026-12-09); før det leste vakten ikke prosjektnavnet da, og sjekket
    // ingenting ved sletting. Linjene leses i rekkefølge, så den siste vinner med eller uten export, som i Compose; ReadEnv
    // holder export-linjene under en annen nøkkel og kan ikke si hvilken som kom sist.
    internal string? ComposeVariable(string name)
    {
        if (!System.IO.File.Exists(File(EnvFileName)))
            return null;
        string? value = null;
        foreach (string raw in System.IO.File.ReadAllLines(File(EnvFileName)))
        {
            string line = raw.Trim();
            int eq = line.IndexOf('=');
            if (line.Length == 0 || line[0] == '#' || eq <= 0)
                continue;
            string key = line.Substring(0, eq).Trim();
            if (key.StartsWith("export", StringComparison.Ordinal) && key.Length > 6 && char.IsWhiteSpace(key[6]))
                key = key.Substring(6).Trim();
            if (key == name)
                value = line.Substring(eq + 1).Trim();
        }
        return value is not null && Unquoted(value) is { Length: > 0 } unquoted ? unquoted : null;
    }

    private static string Unquoted(string value)
        => value.Length >= 2 && value[0] is '"' or '\'' && value[value.Length - 1] == value[0] ? value.Substring(1, value.Length - 2) : value;

    /// <summary>
    /// The version of the terms the package in <paramref name="package"/> requires, from its <c>terms-version</c>; null when
    /// the package has no such file. Throws when the file is there and holds no version.
    /// </summary>
    // Kontrakten med serveren (2026-12-07): én linje, som selfhost-1.0, i pakkeroten. Pakken fra 1.0.0 har ikke filen.
    public static string? TermsVersionIn(string package)
    {
        string path = System.IO.Path.Combine(package, TermsVersionFile);
        if (!System.IO.File.Exists(path))
            return null;
        string version = System.IO.File.ReadAllLines(path).Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";
        if (!TermsVersionShape.IsMatch(version))
            throw new QueueyConfigurationException($"The package's {TermsVersionFile} holds no version of the terms, such as selfhost-1.0.")
            {
                SuggestedAction = "The package is not as its image carries it. Use the package from the server image, unchanged.",
            };
        return version;
    }

    /// <summary>What <c>init</c> or <c>upgrade</c> wrote down, or null for a folder set up by hand.</summary>
    public ServerState? State
        => System.IO.File.Exists(File(StateFile)) ? JsonSerializer.Deserialize<ServerState>(System.IO.File.ReadAllText(File(StateFile)), StateJson) : null;

    /// <summary>The ports: from the state, else the package's defaults.</summary>
    public LocalPorts Ports => State?.Ports ?? new LocalPorts();

    public void WriteState(ServerState state) => System.IO.File.WriteAllText(File(StateFile), JsonSerializer.Serialize(state, StateJson) + "\n");

    /// <summary>
    /// The server image's repository, with its registry: Queuey's images are published on GHCR. The registry is part of
    /// the name on purpose: without one, Docker reads <c>queuey/server</c> as Docker Hub's <c>docker.io/queuey/server</c>,
    /// which is only a mirror of the release versions. The console image sits beside it as
    /// <c>ghcr.io/queuey-ai/console</c>; the package's compose.yaml names that one itself.
    /// </summary>
    public const string ServerImageRepository = "ghcr.io/queuey-ai/server";

    /// <summary>
    /// The server version <c>queuey server init</c> sets up when no <c>--version</c> is given: the Queuey release this
    /// package was released with. <c>queuey server upgrade</c> never uses it; an upgrade always names its version.
    /// </summary>
    // Ett sted for standardversjonen (1.0.1 fra 2026-12-04; 1.0.0 fra 2026-12-02). Den følger klientutgivelsen, ikke serverens siste: en CLI som
    // er gitt ut, setter opp den serveren den ble prøvd mot. Hev den når en ny server skal være standard for nye
    // installasjoner. Intern med vilje: en offentlig const ville blitt bakt inn i den som kompilerer mot den.
    public const string DefaultVersion = "1.0.1";

    /// <summary>The image a version runs, <c>ghcr.io/queuey-ai/server:&lt;version&gt;</c>, as the package's compose.yaml names it.</summary>
    public static string ServerImage(string version) => $"{ServerImageRepository}:{version}";

    /// <summary>Whether <paramref name="version"/> is a pinned version, such as 1.0.0 or 1.0.0-rc.1; never <c>latest</c>.</summary>
    public static bool IsPinnedVersion(string? version) => version is not null && VersionShape.IsMatch(version);

    /// <summary>
    /// The Compose package of <paramref name="version"/>, copied out of its server image into a new temporary folder. The
    /// image is pulled when it is not on this machine. Returns the folder; the caller deletes it.
    /// </summary>
    public static async Task<string> ExtractPackageAsync(string version, Action<string>? log, CancellationToken ct)
    {
        string image = ServerImage(version);
        if ((await ServerDocker.DockerAsync(ct, "image", "inspect", "--format", "{{.Id}}", image)).ExitCode != 0)
        {
            log?.Invoke($"Pulling {image} …");
            DockerResult pulled = await ServerDocker.DockerAsync(ct, "pull", "--quiet", image);
            if (pulled.ExitCode != 0)
                throw new QueueyConfigurationException($"The image {image} is not on this machine, and it could not be pulled: {ServerDocker.Detail(pulled)}")
                {
                    SuggestedAction = $"Check the version, or load the image first (docker load -i <archive>).",
                };
        }

        DockerResult created = await ServerDocker.DockerAsync(ct, "create", image);
        if (created.ExitCode != 0)
            throw new QueueyException($"Could not read {image}: {ServerDocker.Detail(created)}");
        string container = created.Stdout.Trim();

        string target = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "queuey-server-package-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(target);
        try
        {
            DockerResult copied = await ServerDocker.DockerAsync(ct, "cp", $"{container}:{PackageInImage}/.", target);
            if (copied.ExitCode != 0 || !System.IO.File.Exists(System.IO.Path.Combine(target, ComposeFile)))
                throw new QueueyConfigurationException($"{image} has no Compose package in {PackageInImage}.")
                {
                    SuggestedAction = "A local Queuey needs a version that carries its package in the image. Use a newer version, " +
                                      "or set the installation up by hand from the package's README.",
                };
            return target;
        }
        catch
        {
            TryDelete(target);
            throw;
        }
        finally
        {
            await ServerDocker.DockerAsync(CancellationToken.None, "rm", container);
        }
    }

    /// <summary>
    /// Copies every file of an extracted package into the folder, replacing the package's own files and leaving the
    /// installation's. Returns the files, as paths relative to the folder with '/'.
    /// </summary>
    public IReadOnlyList<string> WritePackage(string extracted)
    {
        var written = new List<string>();
        foreach (string source in Directory.EnumerateFiles(extracted, "*", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.Ordinal))
        {
            string relative = System.IO.Path.GetRelativePath(extracted, source).Replace('\\', '/');
            if (IsInstallationsOwn(relative))
                continue;
            if (Inside(relative) is not { } destination)
                continue;
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(destination)!);
            System.IO.File.Copy(source, destination, overwrite: true);
            written.Add(relative);
        }
        return written;
    }

    // En pakke skal aldri ha disse, men skulle den få dem, er det installasjonens filer som gjelder.
    private static bool IsInstallationsOwn(string relative)
        => relative is EnvFileName or OverrideFile or ClientSecretFile or StateFile or DeveloperFile or AppKeyFile
           || relative.StartsWith("backups/", StringComparison.Ordinal)
           || (relative.StartsWith("license/", StringComparison.Ordinal) && relative.EndsWith(".license", StringComparison.Ordinal));

    /// <summary>
    /// The <c>.env</c> of an installation only this machine uses: the bundled Keycloak (profile <c>idp</c>, always on through
    /// <c>COMPOSE_PROFILES</c>), and every address on 127.0.0.1.
    /// </summary>
    /// <summary>
    /// The Compose project of a folder: <c>queuey-</c> and a hash of its path. The package names its project <c>queuey</c>,
    /// so without this two folders on one machine would share containers and volumes, and deleting one installation's data
    /// would delete the other's.
    /// </summary>
    public static string ProjectNameFor(string path)
        => "queuey-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(System.IO.Path.GetFullPath(path)))).Substring(0, 10).ToLowerInvariant();

    public static string LocalEnv(string version, LocalPorts ports, string project, string? acceptedTerms = null) => $"""
        # Written by `queuey server init` for an installation only this machine uses: every address is on 127.0.0.1,
        # without TLS, and the bundled Keycloak signs people in. The settings are the package's; see .env.example and
        # README.md. `queuey server upgrade` changes QUEUEY_VERSION, and QUEUEY_ACCEPT_TERMS when you accept new terms.
        QUEUEY_VERSION={version}
        {TermsLine(acceptedTerms)}COMPOSE_PROFILES=idp
        # This folder's own Compose project, so another installation on this machine is never touched.
        COMPOSE_PROJECT_NAME={project}

        QUEUEY_CONSOLE_URL={ports.ConsoleUrl}
        QUEUEY_API_URL={ports.ApiUrl}
        QUEUEY_INGRESS_URL={ports.IngressUrl}
        QUEUEY_CONSOLE_PORT={ports.Console}
        QUEUEY_API_PORT={ports.Api}
        QUEUEY_INGRESS_PORT={ports.Ingress}

        QUEUEY_OIDC_PROVIDER_ID=oidc
        QUEUEY_OIDC_PROVIDER_NAME=Keycloak
        QUEUEY_OIDC_CONSOLE_CLIENT_ID=queuey-console
        QUEUEY_OIDC_AUDIENCE=queuey-api

        QUEUEY_IDP_URL={ports.IdpUrl}
        QUEUEY_IDP_PORT={ports.Idp}
        QUEUEY_OIDC_AUTHORITY=http://keycloak:8080/realms/queuey
        QUEUEY_OIDC_ISSUER={ports.IdpUrl}/realms/queuey
        QUEUEY_OIDC_REQUIRE_HTTPS_METADATA=false

        """;

    private static string TermsLine(string? accepted) => accepted is null
        ? ""
        : $"{TermsComment(accepted)}\n{AcceptTermsVariable}={accepted}\n";

    private const string TermsCommentStart = "# The " + TermsName + ", version ";

    // Kommentaren over linjen, som init skriver den og upgrade holder den.
    private static string TermsComment(string accepted) => $"{TermsCommentStart}{accepted}, accepted for this installation: {TermsUrl}";

    /// <summary>
    /// <c>compose.override.yaml</c>, which Compose reads after <c>compose.yaml</c>: what makes the installation one for this
    /// machine only. The ports listen on the loopback interface alone, the console may be plain http on 127.0.0.1, and
    /// deliveries may reach this machine as <c>host.docker.internal</c>, where a developer's own receiver runs.
    /// </summary>
    public const string LocalOverride = """
        # Written by `queuey server init`: what makes this installation one for this machine only. Compose reads it after
        # compose.yaml, and `queuey server upgrade` keeps it.
        services:
          server:
            environment:
              # The console is http://127.0.0.1, which the server accepts only when told that only this machine uses it.
              - Cors__AllowLoopbackHttp=true
              # Your own receivers on this machine, as http://host.docker.internal:<port>/...
              # On Linux with Docker Engine the name is the Docker bridge's address on this machine (often 172.17.0.1), so
              # a receiver must listen on that address or on all interfaces, not on 127.0.0.1 alone.
              - Delivery__Egress__AllowedHosts__0=host.docker.internal
            extra_hosts:
              - host.docker.internal:host-gateway
            ports: !override
              - 127.0.0.1:${QUEUEY_API_PORT:-8080}:8080
              - 127.0.0.1:${QUEUEY_INGRESS_PORT:-8081}:8081
          console:
            ports: !override
              - 127.0.0.1:${QUEUEY_CONSOLE_PORT:-3000}:3000
          keycloak:
            ports: !override
              - 127.0.0.1:${QUEUEY_IDP_PORT:-8082}:8080
        """;

    /// <summary>
    /// Writes a file only the user may read, as the client secret, the developer's password and the installation's key are.
    /// A new file next to it is created with that mode, so it is never readable by others, not even for the moment between
    /// writing and a chmod, and then moved over the old one, so a crash never leaves the file half written or gone.
    /// </summary>
    // 2026-12-05: fila ble slettet og laget på nytt, så en avbrutt skriving kunne miste nøkkelen.
    public static void WritePrivate(string path, string content)
    {
        string temp = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))!,
            $".{System.IO.Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temp, options))
            using (var writer = new StreamWriter(stream))
            {
                writer.Write(content);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }
            System.IO.File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try { System.IO.File.Delete(temp); } catch (IOException) { }
            throw;
        }
    }

    /// <summary>
    /// Writes a file a container reads: the console's client secret, which the console's container reads as its own user.
    /// On Linux a bind-mounted file keeps its owner and mode, so a file only this user may read (0600) is unreadable in
    /// the container whenever the user's id is not the container's. It is readable by all (0644) instead, inside the
    /// installation folder, which only this user can enter (<see cref="CreatePrivate"/>): no other user on the machine
    /// reaches the file, and Docker mounts it by its own right.
    /// </summary>
    // Funnet 2026-12-02 på en ren Linux-runner: konsollet startet på nytt i løkke med «AUTH_CLIENT_SECRET_FILE … cannot be
    // read». Docker Desktop viser filene som lesbare uansett eier, så det syntes aldri på macOS.
    public static void WriteForContainers(string path, string content)
    {
        if (System.IO.File.Exists(path))
            System.IO.File.Delete(path);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = ReadableInContainers;
        using var stream = new FileStream(path, options);
        using var writer = new StreamWriter(stream);
        writer.Write(content);
        // Opprettingsmodusen kuttes av prosessens umask; denne settes derfor også etterpå.
        if (!OperatingSystem.IsWindows())
            System.IO.File.SetUnixFileMode(path, ReadableInContainers);
    }

    /// <summary>The mode of a file a container reads as another user: 0644.</summary>
    internal const UnixFileMode ReadableInContainers =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;

    private const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>
    /// Creates the installation folder so only the user can enter it (0700), and sets that mode on a folder that exists.
    /// Only the folder's owner may set it, so a folder someone else made is refused.
    /// </summary>
    // Security review av 4.9 (2026-11-12): en tom mappe en annen bruker har laget med 0777 (/tmp/queuey) ble godtatt, og
    // den brukeren kunne bytte compose.yaml før neste `up`.
    public void CreatePrivate()
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(Path);
            return;
        }
        Directory.CreateDirectory(Path, Private);
        try
        {
            System.IO.File.SetUnixFileMode(Path, Private);
        }
        catch (UnauthorizedAccessException)
        {
            throw new QueueyConfigurationException($"{Path} belongs to another user, so an installation is not made there.")
            {
                SuggestedAction = "Choose a folder of your own, such as the default ~/.queuey/server.",
            };
        }
    }

    /// <summary>Throws when others than the user may write in the folder, so they could change what Compose runs.</summary>
    public void RequirePrivate()
    {
        if (OperatingSystem.IsWindows() || !Directory.Exists(Path))
            return;
        UnixFileMode mode = System.IO.File.GetUnixFileMode(Path);
        if ((mode & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
            throw new QueueyConfigurationException($"Others than you may write in {Path}, so they could change what it runs. Nothing was started.")
            {
                SuggestedAction = $"Run `chmod 700 {Path}` if the folder is yours, and check its files.",
            };
    }

    /// <summary>Whether the folder is missing or empty, the only places init writes to.</summary>
    public bool IsMissingOrEmpty => !Directory.Exists(Path) || !Directory.EnumerateFileSystemEntries(Path).Any();

    /// <summary>A path in the folder from a relative path, or null when it would lead outside it.</summary>
    public string? Inside(string relative)
    {
        string full = System.IO.Path.GetFullPath(System.IO.Path.Combine(Path, relative));
        return full.StartsWith(Path + System.IO.Path.DirectorySeparatorChar, StringComparison.Ordinal) ? full : null;
    }

    /// <summary>A random secret as hex, as the package's README makes the client secret with <c>openssl rand -hex 32</c>.</summary>
    public static string RandomHex(int bytes) => Convert.ToHexString(RandomNumberGenerator.GetBytes(bytes)).ToLowerInvariant();

    /// <summary>Sets <c>QUEUEY_VERSION</c> in <c>.env</c>, leaving every other line as it was.</summary>
    public void SetVersion(string version) => SetEnv("QUEUEY_VERSION", version);

    /// <summary>
    /// Sets <c>QUEUEY_ACCEPT_TERMS</c> in <c>.env</c> to the version of the terms accepted, with the comment init writes above
    /// it, leaving every other line as it was.
    /// </summary>
    // Linjen byttes der den står, og kommentaren rett over den følger med når den er init sin; en linje uten den får ingen.
    // Står linjen ikke der, legges begge til nederst.
    public void AcceptTerms(string termsVersion)
    {
        string path = File(EnvFileName);
        var lines = new List<string>(System.IO.File.Exists(path) ? System.IO.File.ReadAllLines(path) : Array.Empty<string>());
        int at = lines.FindIndex(l => l.TrimStart().StartsWith(AcceptTermsVariable + "=", StringComparison.Ordinal));
        if (at < 0)
            lines.AddRange(new[] { TermsComment(termsVersion), AcceptTermsVariable + "=" + termsVersion });
        else
        {
            for (int i = at; i < lines.Count; i++)
                if (lines[i].TrimStart().StartsWith(AcceptTermsVariable + "=", StringComparison.Ordinal))
                    lines[i] = AcceptTermsVariable + "=" + termsVersion;
            if (at > 0 && lines[at - 1].StartsWith(TermsCommentStart, StringComparison.Ordinal))
                lines[at - 1] = TermsComment(termsVersion);
        }
        System.IO.File.WriteAllText(path, string.Join("\n", lines) + "\n");
    }

    // Linjen byttes der den står, eller legges til nederst.
    private void SetEnv(string name, string value)
    {
        string path = File(EnvFileName);
        string[] lines = System.IO.File.Exists(path) ? System.IO.File.ReadAllLines(path) : Array.Empty<string>();
        bool found = false;
        for (int i = 0; i < lines.Length; i++)
        {
            if (lines[i].TrimStart().StartsWith(name + "=", StringComparison.Ordinal))
            {
                lines[i] = name + "=" + value;
                found = true;
            }
        }
        IEnumerable<string> result = found ? lines : lines.Append(name + "=" + value);
        System.IO.File.WriteAllText(path, string.Join("\n", result) + "\n");
    }

    /// <summary>The <c>NAME=value</c> lines of an env file. Comments and blank lines are skipped; quotes are not interpreted.</summary>
    public static Dictionary<string, string> ReadEnv(string path)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string raw in System.IO.File.ReadAllLines(path))
        {
            string line = raw.Trim();
            int eq = line.IndexOf('=');
            if (line.Length == 0 || line[0] == '#' || eq <= 0)
                continue;
            values[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
        }
        return values;
    }

    public static void TryDelete(string folder)
    {
        try { Directory.Delete(folder, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
