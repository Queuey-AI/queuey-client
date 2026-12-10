using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Queuey.Client;
using Queuey.Server.Hosting;

namespace Queuey.Client.Cli;

/// <summary>
/// <c>queuey server</c>: runs a self-hosted Queuey on this machine with Docker Compose, from the package the server image
/// carries for its version. The folder it works in is the package's own, so every step can also be done by hand with
/// <c>docker compose</c> as the package's README describes.
///
/// <code>
/// queuey server init     [--version &lt;v&gt;] [--dir &lt;path&gt;] [--email &lt;e&gt;] [--accept-terms &lt;terms&gt;] [--console-port …]
/// queuey server start    [--dir] [--no-test]
/// queuey server status   [--dir] [--json]
/// queuey server logs     [service …] [--dir] [--follow] [--tail n] [--since t]
/// queuey server stop     [--dir] [--delete-data [--yes]]
/// queuey server upgrade  --version &lt;v&gt; [--dir] [--accept-terms &lt;terms&gt;] [--no-test]
/// queuey server key      [--dir] [--write &lt;file&gt; | --show-secret] [--json]
/// queuey server license  [install &lt;file&gt;] [--dir] [--json]
/// </code>
/// </summary>
// Selfhost 4.8 (2026-11-12). Pakken hentes ut av serverimaget for samme versjon, så CLI-en og Compose-pakken kan ikke gå i
// utakt: det finnes bare én kopi, i Queuey-repoet (deploy/compose), og den følger imaget. CLI-en eier bare filene som er
// installasjonens egne.
internal static class ServerCommand
{
    private static readonly string[] Ports = { "console-port", "api-port", "ingress-port", "idp-port" };

    internal static readonly Dictionary<string, CommandOptions> Verbs = new(StringComparer.Ordinal)
    {
        ["init"] = new("server init", values: new[] { "dir", "version", "email", "accept-terms" }.Concat(Ports)),
        ["start"] = new("server start", flags: new[] { "no-test" }, values: new[] { "dir" }),
        ["status"] = new("server status", flags: new[] { "json" }, values: new[] { "dir" }),
        ["logs"] = new("server logs", flags: new[] { "follow", "timestamps" }, values: new[] { "dir", "tail", "since" }, positionals: 16),
        ["stop"] = new("server stop", flags: new[] { "delete-data", "yes" }, values: new[] { "dir" },
            hints: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["volumes"] = "Deleting the data is --delete-data, which asks first.",
                ["force"] = "Deleting the data is --delete-data, which asks first.",
            }),
        ["upgrade"] = new("server upgrade", flags: new[] { "no-test" }, values: new[] { "dir", "version", "accept-terms" }),
        ["key"] = ServerKeyCommand.Options,
        ["license"] = ServerLicenseCommand.Options,
    };

    /// <summary>Whether a person is at a terminal. A seam: the tests are never at one.</summary>
    internal static Func<bool> IsTerminal { get; set; } = () => !Console.IsInputRedirected && !Console.IsOutputRedirected;

    /// <summary>Reads the person's answer. A seam, so a test can answer.</summary>
    internal static Func<string?> ReadLine { get; set; } = Console.ReadLine;

    /// <summary>Reads a password without showing it. A seam, so a test can answer.</summary>
    internal static Func<CancellationToken, string?> ReadSecret { get; set; } = ReadHidden;

    /// <summary>
    /// The installation folder when neither <c>--dir</c> nor <c>QUEUEY_SERVER_DIR</c> names one, <c>~/.queuey/server</c>: the
    /// one installation that gets the CLI profile <c>local</c>. A seam: the tests use their own folder.
    /// </summary>
    internal static Func<string> DefaultFolder { get; set; } = () => ServerFolder.Resolve(null, _ => null).Path;

    /// <summary>The CLI profile <c>queuey server start</c> writes for the installation in <see cref="DefaultFolder"/>.</summary>
    internal const string LocalProfile = "local";

    public static async Task<int> RunAsync(string[] args)
    {
        string sub = args.Length > 0 ? args[0] : string.Empty;
        string[] rest = args.Length > 1 ? args[1..] : Array.Empty<string>();
        if (sub is "" or "help" or "-h" or "--help")
        {
            Console.WriteLine(Usage.Text);
            return sub.Length == 0 ? ExitCodes.Usage : ExitCodes.Success;
        }

        if (!Verbs.TryGetValue(sub, out CommandOptions? options))
            return CliErrors.Write(CliErrors.WantsJson(rest), "unknown_subcommand",
                $"Unknown server subcommand '{CliErrors.Shown(sub)}'. Expected: {string.Join(" | ", Verbs.Keys)}.", action: null, status: null, ExitCodes.Usage);

        if (!options.TryParse(rest, out ArgMap map, out int failure)) return failure;
        if (map.Has("help") || map.Has("h")) { Console.WriteLine(Usage.Text); return ExitCodes.Success; }
        // Verbet og filen sjekkes før Docker spørres: en fil som ikke er en lisens, endrer ingenting. Uten verb er den null, og
        // kommandoen viser lisensen.
        ServerLicenseCommand.Request? license = sub == "license" ? ServerLicenseCommand.Parse(map) : null;

        // Ctrl+C stopper det som venter (logs --follow, start), og docker med det.
        using var cancel = new CancellationTokenSource();
        ConsoleCancelEventHandler onCancel = (_, e) => { e.Cancel = true; cancel.Cancel(); };
        Console.CancelKeyPress += onCancel;
        try
        {
            ServerFolder folder = ServerFolder.Resolve(map.Get("dir"), CliHost.Env);
            await ServerDocker.RequireComposeAsync(cancel.Token);
            // Det som endrer installasjonen, tar samme lås som Queuey.Server.Hosting, så en AppHost som starter samtidig venter.
            using FolderLock? held = sub is "init" or "start" or "stop" or "upgrade" || license is not null
                ? await FolderLock.TakeAsync(folder, Console.Error.WriteLine, cancel.Token)
                : null;
            return sub switch
            {
                "init" => await InitAsync(folder, map, cancel.Token),
                "start" => await StartAsync(folder, map, cancel.Token),
                "status" => await StatusAsync(folder, map.Has("json"), cancel.Token),
                "logs" => await LogsAsync(folder, map, cancel.Token),
                "stop" => await StopAsync(folder, map, cancel.Token),
                "upgrade" => await UpgradeAsync(folder, map, cancel.Token),
                "key" => ServerKeyCommand.Run(folder, map),
                "license" => license is null
                    ? await ServerLicenseCommand.ShowAsync(folder, map.Has("json"), cancel.Token)
                    : await ServerLicenseCommand.InstallAsync(folder, license, map.Has("json"), cancel.Token),
                _ => ExitCodes.Usage,
            };
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            return ExitCodes.RuntimeError;
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
        }
    }

    // ── init ────────────────────────────────────────────────────────────

    private static async Task<int> InitAsync(ServerFolder folder, ArgMap map, CancellationToken ct)
    {
        // Uten --version settes standardversjonen opp. Står --version uten verdi, er det en feil, ikke standarden; og
        // upgrade krever alltid versjonen.
        string version = map.Has("version") ? RequireVersion(map) : ServerFolder.DefaultVersion;
        LocalPorts ports = ReadPorts(map);
        string? email = map.Get("email")?.Trim();
        if (email is not null && !IsEmail(email))
            return CliErrors.Usage(map, "invalid_value", $"--email takes an email address; got '{CliErrors.Shown(email)}'.");
        RequireTermsValue(map);

        if (folder.HasPackage)
            return CliErrors.Usage(map, "already_initialized", $"{folder.Path} already holds an installation ({ServerFolder.ComposeFile} is there).",
                "Start it with `queuey server start`, or move to another version with `queuey server upgrade --version <version>`. " +
                "Use --dir for a second installation somewhere else.");
        if (!folder.IsMissingOrEmpty)
            return CliErrors.Usage(map, "folder_not_empty", $"{folder.Path} is not empty, and init writes only into a new or empty folder.",
                "Choose another --dir, such as a new folder for the installation.");

        // Vilkårene først, så e-posten. Uten --email spør init i en terminal; uten en terminal (CI, et skript) gjelder
        // standarden, som før. Versjonen pakken krever, står bare i pakken; den huskes til et nei skal nevne den.
        string? required = null;
        bool made = await Installation.InitAsync(folder, version, ports,
            () => email ?? (IsTerminal() ? AskEmail() : LocalDeveloper.DefaultEmail),
            terms =>
            {
                required = terms;
                return AcceptTerms(map, terms, "Queuey was not set up.", upgrading: false);
            }, Console.Error.WriteLine, ct);
        if (!made)
        {
            Console.WriteLine($"{ServerFolder.TermsName} ({required}) were not accepted. Queuey was not set up. Read them at {ServerFolder.TermsUrl}, " +
                              $"then run queuey server init again and type accept, or give --accept-terms {required}.");
            return ExitCodes.Usage;
        }

        Console.WriteLine($"Queuey {version} is set up in {folder.Path}, for this machine only.");
        Console.WriteLine($"  console  {ports.ConsoleUrl}");
        Console.WriteLine($"  API      {ports.ApiUrl}");
        Console.WriteLine($"  ingress  {ports.IngressUrl}");
        Console.WriteLine($"  sign-in  {ports.IdpUrl} (the bundled Keycloak)");
        Console.WriteLine();
        Console.WriteLine("Next: queuey server start");
        return ExitCodes.Success;
    }

    // ── vilkårene ───────────────────────────────────────────────────────
    // Vedtatt 2026-12-07: aksepten er linjen QUEUEY_ACCEPT_TERMS=<versjon> i .env og ligger bare i installasjonen. Serveren
    // starter ikke uten den. Verdien er versjonen pakken krever (terms-version), sammenlignet eksakt; bare ordet accept godtar.

    // Et --accept-terms uten verdi er en feil før noe hentes, ikke et ja.
    private static void RequireTermsValue(ArgMap map)
    {
        if (map.Has("accept-terms") && string.IsNullOrWhiteSpace(map.Get("accept-terms")))
            throw new CliUsageException("missing_argument",
                $"--accept-terms takes the version of the {ServerFolder.TermsName} you accept, such as selfhost-1.0.",
                $"Read the terms at {ServerFolder.TermsUrl}, and give the version you accept.");
    }

    /// <summary>
    /// Whether the terms of version <paramref name="required"/> are accepted: by <c>--accept-terms</c> naming that version, or
    /// at a terminal by typing accept. Throws when the flag names another version, or when there is neither.
    /// </summary>
    // Versjonen er alltid pakkens. Versjonen som ble gitt, vises ikke: det kan være limt inn noe annet.
    private static bool AcceptTerms(ArgMap map, string required, string nothing, bool upgrading)
    {
        if (map.Get("accept-terms")?.Trim() is { Length: > 0 } given)
        {
            if (string.Equals(given, required, StringComparison.Ordinal))
                return true;
            throw new CliUsageException("terms_version_mismatch",
                $"{ServerFolder.TermsName} ({required}) have not been accepted: --accept-terms names another version. {nothing}",
                $"Read them at {ServerFolder.TermsUrl}, then run the command again with --accept-terms {required}.");
        }
        // Et avvist init etterlater en låsfil, så det sies at Queuey ikke ble satt opp, ikke at ingenting ble endret (2026-12-08).
        // Upgrade har en installasjon fra før, og der sies det at oppgraderingen ikke ble gjort (2026-12-09).
        if (!IsTerminal())
            throw new CliUsageException("terms_not_accepted",
                $"{ServerFolder.TermsName} ({required}) have not been accepted. Read them at {ServerFolder.TermsUrl}, " +
                $"then run the command again with --accept-terms {required}. " +
                (upgrading ? "The upgrade was not applied." : "Queuey was not set up."), action: null);

        if (upgrading)
        {
            Console.WriteLine($"Before upgrading this installation, read the {ServerFolder.TermsName} ({required}):");
            Console.WriteLine(ServerFolder.TermsUrl);
            Console.Write("To accept these terms and continue, type accept: ");
        }
        else
        {
            Console.WriteLine($"Queuey Self-Hosted is licensed under the {ServerFolder.TermsName}, version {required}:");
            Console.WriteLine($"  {ServerFolder.TermsUrl}");
            Console.Write("Type accept to accept them for this installation: ");
        }
        return ReadLine()?.Trim() == "accept";
    }

    private static bool IsEmail(string email) => email.Count(c => c == '@') == 1 && !email.StartsWith('@') && !email.EndsWith('@');

    private static string AskEmail()
    {
        while (true)
        {
            Console.Write($"Your email, to sign in to the console with (Enter for {LocalDeveloper.DefaultEmail}): ");
            string answer = ReadLine()?.Trim() ?? "";
            if (answer.Length == 0)
                return LocalDeveloper.DefaultEmail;
            if (IsEmail(answer))
                return answer;
            Console.WriteLine($"That is not an email address: '{CliErrors.Shown(answer)}'.");
        }
    }

    private static string RequireVersion(ArgMap map)
    {
        string? version = map.Get("version")?.Trim();
        if (string.IsNullOrEmpty(version))
            throw new CliUsageException("missing_argument", "Missing --version <version>, such as 1.0.0.",
                "The version is pinned: an installation runs the version you name until you upgrade it.");
        if (!ServerFolder.IsPinnedVersion(version))
            throw new CliUsageException("invalid_value", $"--version takes a pinned version such as 1.0.0 or 1.0.0-rc.1; got '{CliErrors.Shown(version)}'.", null);
        return version;
    }

    private static LocalPorts ReadPorts(ArgMap map)
    {
        int Port(string option, int fallback)
        {
            string? value = map.Get(option);
            if (value is null) return fallback;
            if (!int.TryParse(value, out int port) || port is < 1 or > 65535)
                throw new CliUsageException("invalid_value", $"--{option} takes a port, 1–65535; got '{CliErrors.Shown(value)}'.", null);
            return port;
        }

        var defaults = new LocalPorts();
        var ports = new LocalPorts(Port("console-port", defaults.Console), Port("api-port", defaults.Api),
            Port("ingress-port", defaults.Ingress), Port("idp-port", defaults.Idp));
        if (new[] { ports.Console, ports.Api, ports.Ingress, ports.Idp }.Distinct().Count() != 4)
            throw new CliUsageException("invalid_value", "The four ports must differ.", null);
        return ports;
    }

    // ── start ───────────────────────────────────────────────────────────

    private static async Task<int> StartAsync(ServerFolder folder, ArgMap map, CancellationToken ct)
    {
        folder.RequirePackage();
        await Installation.GuardAsync(folder, ct);
        await Installation.UpAsync(folder, Console.Error.WriteLine, ct);
        return await AfterStartAsync(folder, testDelivery: !map.Has("no-test"), ct);
    }

    private static async Task<int> AfterStartAsync(ServerFolder folder, bool testDelivery, CancellationToken ct)
    {
        LocalPorts ports = folder.Ports;
        await Installation.WaitForHealthyAsync(folder, TimeSpan.FromMinutes(4), ct);

        Console.WriteLine($"Queuey {folder.Version} is running.");
        Console.WriteLine($"  console  {ports.ConsoleUrl}");
        Console.WriteLine($"  ingress  {ports.IngressUrl}");

        if (folder.State is not { } state)
        {
            Console.WriteLine("No test delivery: this installation was not made by `queuey server init`, so the CLI has nobody to sign in as.");
            return ExitCodes.Success;
        }

        using HttpClient http = Http();
        // Spørsmålene stilles bare i en terminal. Uten en (CI, et skript) er alt som før: et generert passord, og en feil der
        // et valgt passord trengs.
        bool interactive = IsTerminal();
        bool isNew = LocalDeveloper.Read(folder) is null;
        DeveloperRecord developer = await LocalDeveloper.EnsureAsync(folder, state.DeveloperEmail, http, ct,
            interactive ? ChoosePassword(folder, state.DeveloperEmail, ct) : null);

        // Konsollets adresse står rett over; den gjentas ikke.
        Console.WriteLine();
        Console.WriteLine((developer.PasswordChosen
                              ? $"Sign in to the console as {developer.Email}, with the password you chose; it is not kept anywhere."
                              : $"Sign in to the console as {developer.Email}; the password is in {folder.File(ServerFolder.DeveloperFile)}.") +
                          (isNew ? " You are the installation's owner." : ""));

        // Installasjonens nøkkel, som CLI-en, profilen local og MCP bruker. Den lages ved første start og gjenbrukes mens den
        // virker. En nøkkel noen har innskrenket i konsollet, beholdes, og testen hoppes over.
        AppKeyRecord? previous = AppKeyRecord.Read(folder);
        AppKeyRecord? key = null;
        bool narrowed = false;
        try
        {
            (key, narrowed) = await AppKey.KeepOrMakeAsync(folder, developer, http, ct, interactive ? AskPassword(developer.Email, ct) : null,
                line => Console.Error.WriteLine($"Note: {line}"));
        }
        // En fryst installasjon lager ingen ny nøkkel (API-et svarer installation_frozen), og det er ikke en feil ved starten.
        catch (QueueyException ex) when (ex.ErrorCode == TestDelivery.FrozenCode)
        {
        }
        // Innloggingstjenesten avgjør profilen: med den logger personen inn i profilen local og får alt de selv kan; uten den
        // står nøkkelen der, som er det eneste CLI-en kan bruke.
        bool signIn = await SignInIsOnAsync(http, ports, ct);
        string profile = LocalProfileLine(folder, key, narrowed, previous?.ApiKey, signIn);

        if (testDelivery)
            await TestDeliveryAsync(folder, key, narrowed, http, ct);

        Console.WriteLine();
        Console.WriteLine(profile);
        if (key is not null)
            Console.WriteLine(narrowed ? NarrowedAppLine : AppLine);
        foreach (string line in McpLines(ports, signIn, key is not null))
            Console.WriteLine(line);
        return ExitCodes.Success;
    }

    // Testleveringen kjører med nøkkelen, også når passordet er valgt og ikke lagret. Uten nøkkel (en fryst installasjon lager
    // ingen), eller med en nøkkel noen har innskrenket, hoppes den over.
    // En test som hoppes over, er én linje som begynner «Test delivery skipped:». Framdriftslinjen «Test delivery … » skrives
    // først når køen er satt til levering, så den ikke står foran en slik linje.
    private static async Task TestDeliveryAsync(ServerFolder folder, AppKeyRecord? key, bool narrowed, HttpClient http, CancellationToken ct)
    {
        Console.WriteLine();
        if (key is null)
        {
            Console.WriteLine("Test delivery skipped: the installation is frozen, so it cannot make the key the test runs with. " +
                              "What runs keeps running; `queuey server license` says why it is frozen.");
            return;
        }
        if (narrowed)
        {
            Console.WriteLine("Test delivery skipped: the installation's key may no longer read the workspace's queues, so start keeps it as it is " +
                              $"and does not run the test. {AppKey.NarrowedAction(folder)}");
            return;
        }

        bool started = false;
        // Avvises en endring etter at framdriftslinjen er skrevet (frysingen kom midt i testen), avsluttes den først.
        void Skipped(string line)
        {
            if (started)
                Console.WriteLine();
            Console.WriteLine(line);
        }

        TestDeliveryResult result;
        try
        {
            result = await TestDelivery.RunAsync(folder, key, http, ct, () =>
            {
                Console.Write("Test delivery … ");
                started = true;
            });
        }
        // Funnet 2026-12-04 i en ende-til-ende-kjøring: en fryst installasjon avviser endringen som setter køen til levering,
        // og start (og upgrade) endte med feil selv om installasjonen kjørte. Frysingen er ikke en feil ved starten.
        catch (QueueyException ex) when (ex.ErrorCode == TestDelivery.FrozenCode)
        {
            Skipped($"Test delivery skipped: this installation is frozen, so Queuey could not switch queue `{TestDelivery.QueueName}` to delivery mode. " +
                    "Existing delivery continues. Run `queuey server license` for details.");
            return;
        }
        // Bare en arkivert server-test finnes: den tas ikke tilbake uten personen, og ingressen tar ikke imot til den.
        catch (QueueyException ex) when (ex.ErrorCode == TestDelivery.ArchivedCode)
        {
            Skipped($"Test delivery skipped: the queue {TestDelivery.QueueName} in workspace {key.Tenant} is archived, so the test does not use it. " +
                    "Restore the queue in the console, then run this command again.");
            return;
        }
        Console.WriteLine($"{result.EventId} went in through the ingress and reached a receiver on this machine in {result.Took.TotalMilliseconds:0} ms " +
                          (result.StillDelivering is null ? $"(queue {TestDelivery.QueueName}, now set to log only)." : $"(queue {TestDelivery.QueueName})."));
        // Feilen settes inn uten sitt eget punktum, så setningen slutter med ett.
        if (result.StillDelivering is { } why)
            Console.Error.WriteLine($"Queue `{TestDelivery.QueueName}` still sends events to a stopped receiver, so those events are being held. " +
                                    $"Set the queue to log-only in the console. The change failed: {why.TrimEnd().TrimEnd('.')}.");
    }

    // Profilen local: bare for installasjonen i standardmappen, og bare når den ikke peker et annet sted. Med
    // innloggingstjenesten på skrives den uten nøkkel, så `queuey login --profile local` gir personen alt de selv kan: en
    // nøkkel i profilen vinner over innloggingen og henter ikke lagrede eventer. Login finner adressen i profilen. En nøkkel
    // som ikke er installasjonens (nå eller før denne starten), byttes aldri ut. Linjen sier hva som skjedde, og hva personen
    // gjør. En profil som ikke kan skrives, feiler ikke starten: installasjonen kjører.
    // 2026-12-05: en nøkkel noen har innskrenket i konsollet, skrives ikke til profilen, og en profil uten nøkkel får ingen
    // mens personen har en innlogging for installasjonen: nøkkelen ville vunnet over den uten at personen valgte det. Det
    // gjelder også når innloggingstjenesten ikke svarte nå (et tidsavbrudd, en tjeneste som starter).
    private static string LocalProfileLine(ServerFolder folder, AppKeyRecord? key, bool narrowed, string? previousKey, bool signIn)
    {
        LocalPorts ports = folder.Ports;
        string here = signIn ? $" `queuey login --api-base {ports.ApiUrl}` signs the CLI in to this one." : "";
        string defaultFolder = DefaultFolder();
        if (!string.Equals(folder.Path, defaultFolder, StringComparison.Ordinal))
            return $"CLI: the profile {LocalProfile} is only written for the installation in {defaultFolder}." +
                   (signIn ? here : " For this one, give the CLI the QUEUEY_ variables `queuey server key --show-secret` prints.");
        if (key is null)
            return $"CLI: the profile {LocalProfile} was not written: the installation is frozen, so it has no key to put in it.{here}";
        if (narrowed)
            return $"CLI: the profile {LocalProfile} was not touched: the installation's key may no longer read the workspace's queues." +
                   (signIn ? here : $" {AppKey.NarrowedAction(folder)}");

        try
        {
            bool loggedIn = !signIn && HasLogin(ports.ApiUrl);
            var (outcome, path, elsewhere) = UserProfiles.WriteInstallation(LocalProfile, CliHost.Env, signIn ? null : key.ApiKey,
                key.License, key.Tenant, ports.ApiUrl, ports.IngressUrl, previousKey, loggedIn);
            return outcome switch
            {
                UserProfiles.InstallationProfile.PointsElsewhere =>
                    $"CLI: the profile {LocalProfile} in {path} points to {TerminalText.Line(elsewhere ?? "")}, so it was left as it is. " +
                    $"Rename that profile, and the next start writes {LocalProfile} for this installation.{here}",
                UserProfiles.InstallationProfile.KeyWins =>
                    $"CLI: the profile {LocalProfile} in {path} has an apiKey, which wins over a login. To work as yourself, remove " +
                    $"\"apiKey\" from it, then run `queuey login --profile {LocalProfile}`.",
                UserProfiles.InstallationProfile.OtherKey =>
                    $"CLI: the profile {LocalProfile} in {path} has another API key than the installation's, so it was left as it is. " +
                    $"To use the installation's key there, remove \"apiKey\" from it, and the next start writes it.",
                UserProfiles.InstallationProfile.LoggedIn =>
                    $"CLI: the profile {LocalProfile} in {path} has no API key, and this machine has a login for {ports.ApiUrl}, so the " +
                    "installation's key was not put in it: a key there would win over the login. To use the key there anyway, add it as " +
                    "\"apiKey\"; `queuey server key --show-secret` shows it.",
                _ when signIn =>
                    $"CLI: run `queuey login --profile {LocalProfile}` and approve it once in the browser. Then `queuey --profile {LocalProfile} …` works as you.",
                _ => $"CLI: `queuey --profile {LocalProfile} …` works now, with the installation's key (in {path}).",
            };
        }
        catch (Exception ex) when (ex is QueueyConfigurationException or CliFileException)
        {
            return $"CLI: the profile {LocalProfile} was not written: {ex.Message}";
        }
    }

    // En lagret innlogging for API-verten, slik login lagrer den (LoginStore.HostKey), uansett lisens.
    private static bool HasLogin(string apiUrl)
        => LoginStore.Read(LoginStore.PathOf(CliHost.Env)).For(LoginStore.HostKey(new Uri(apiUrl, UriKind.Absolute))).Any();

    // Hva nøkkelen kan, sagt én gang, med den samme setningen som README-ene (AppKey.WhatItMay).
    private static readonly string AppLine = $"App: `queuey server key --write .env` gives an app the installation's key. {AppKey.WhatItMay}";

    private const string NarrowedAppLine =
        "App: `queuey server key --write .env` gives an app the installation's key, which someone narrowed.";

    // MCP: med innloggingstjenesten på (/.well-known/oauth-authorization-server svarer) logger klienten inn i nettleseren, og
    // linjen har ingen nøkkel. Uten den tar /mcp bare en API-nøkkel, i X-Api-Key, og uten nøkkel (fryst) lover linjen ingen.
    // Nøkkelen selv står aldri i teksten. --show-secret skriver flere linjer enn nøkkelen, så linjen sier ikke at den kan
    // sendes rett inn i en variabel.
    internal static IReadOnlyList<string> McpLines(LocalPorts ports, bool signIn, bool hasKey)
    {
        string mcp = $"{ports.ApiUrl}/mcp";
        var lines = new List<string> { $"MCP (how AI clients connect to Queuey): {mcp}" };
        if (signIn)
        {
            lines.Add($"  Add it to an AI client, such as Claude Code: claude mcp add --transport http queuey {mcp}");
            lines.Add("  The client signs you in in the browser.");
        }
        else if (!hasKey)
        {
            lines.Add("  It takes the installation's key, and the installation has none yet.");
        }
        else
        {
            lines.Add($"  Add it to an AI client with the installation's key, such as Claude Code: claude mcp add --transport http queuey {mcp} " +
                      "--header 'X-Api-Key: ${QUEUEY_API_KEY}'");
            lines.Add("  QUEUEY_API_KEY must hold the key where the client runs; `queuey server key --show-secret` shows it.");
        }
        return lines;
    }

    private static async Task<bool> SignInIsOnAsync(HttpClient http, LocalPorts ports, CancellationToken ct)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            using HttpResponseMessage answer = await http.GetAsync($"{ports.ApiUrl}/.well-known/oauth-authorization-server", wait.Token);
            return answer.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return false;
        }
    }

    // Passordet personen velger ved første start: to ganger, skjult. Enter gir et generert, som lagres. Det valgte lagres aldri.
    private static Func<string?, string?> ChoosePassword(ServerFolder folder, string email, CancellationToken ct) => refused =>
    {
        if (refused is not null)
            Console.WriteLine($"{refused.TrimEnd('.')}. Choose another.");
        while (true)
        {
            Console.Write($"Choose a password for {email} to sign in to the console. It is kept nowhere, so remember it. " +
                          $"Enter for a generated one, kept in developer.json in {folder.Path}: ");
            string? first = ReadSecret(ct);
            if (string.IsNullOrEmpty(first))
                return null;
            Console.Write("Type it again: ");
            if (ReadSecret(ct) == first)
                return first;
            Console.WriteLine("The two did not match.");
        }
    };

    // En ny nøkkel trengs, og passordet personen valgte, står ikke på disk.
    private static Func<string?, string?> AskPassword(string email, CancellationToken ct) => why =>
    {
        Console.WriteLine(why ?? $"The installation needs a new key, which is made by signing in as {email}.");
        Console.Write("Your password (it is not kept): ");
        return ReadSecret(ct);
    };

    // Tastene leses uten ekko. Ctrl+C stopper ikke ReadKey, så det ventes på en tast mens avbruddet sjekkes.
    private static string? ReadHidden(CancellationToken ct)
    {
        var typed = new StringBuilder();
        while (true)
        {
            while (!Console.KeyAvailable)
            {
                ct.ThrowIfCancellationRequested();
                Thread.Sleep(25);
            }
            ConsoleKeyInfo key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                Console.WriteLine();
                return typed.ToString();
            }
            if (key.Key == ConsoleKey.Backspace)
            {
                if (typed.Length > 0)
                    typed.Length--;
            }
            else if (!char.IsControl(key.KeyChar))
            {
                typed.Append(key.KeyChar);
            }
        }
    }

    private static HttpClient Http()
        => CliHost.TestHandler is { } handler
            ? new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(30) }
            : new HttpClient { Timeout = TimeSpan.FromSeconds(30) };

    // ── status ──────────────────────────────────────────────────────────

    private static async Task<int> StatusAsync(ServerFolder folder, bool json, CancellationToken ct)
    {
        folder.RequirePackage();
        // Status leser bare, og viser tilstanden også uten aksepten; Compose leser containerne etter etikettene da. Den sier
        // at vilkårene mangler, og at start vil nekte, i stedet for å nekte selv (2026-12-08).
        string? notAccepted = Installation.TermsNotAcceptedFor(folder);
        IReadOnlyList<ServiceState> services = await Installation.ServicesAsync(folder, ct);
        LocalPorts ports = folder.Ports;
        bool healthy = services.Count > 0
                       && services.Where(s => !Installation.OneShot.Contains(s.Service)).All(s => s.Healthy)
                       && services.Where(s => Installation.OneShot.Contains(s.Service)).All(s => s.Completed);
        // Etter `stop` står containerne igjen som exited; da er installasjonen stoppet, ikke halvveis.
        string state = services.All(s => !s.Running) ? "stopped" : healthy ? "running" : "degraded";

        // Lisensen leses bare fra en server som kjører (steg 1.3), og den endrer aldri utgangskoden: den sier hva
        // installasjonen har lov til, ikke om den virker.
        LicenseAnswer license = services.Any(s => s.Service == "server" && s.Running)
            ? await ServerLicense.ReadAsync(folder, ct)
            : LicenseAnswer.Missing("not read, because the server is not running.");

        if (json)
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                folder = folder.Path,
                version = folder.Version,
                state,
                madeByInit = folder.State is not null,
                addresses = folder.State is null ? null : new { console = ports.ConsoleUrl, api = ports.ApiUrl, ingress = ports.IngressUrl, signIn = ports.IdpUrl, mcp = $"{ports.ApiUrl}/mcp" },
                developer = folder.State is null ? null : LocalDeveloper.Read(folder)?.Email,
                services = services.Select(s => new { service = s.Service, state = s.State, health = s.Health.Length == 0 ? null : s.Health, exitCode = s.Running ? (int?)null : s.ExitCode }),
                license = license.Json,
                licenseUnavailable = license.Unavailable,
                terms = folder.TermsVersion is { } required ? new { version = required, accepted = notAccepted is null } : null,
            }, CliHost.JsonOut));
        }
        else
        {
            Console.WriteLine($"Queuey {folder.Version ?? "(no QUEUEY_VERSION)"} in {folder.Path}: {state}");
            foreach (ServiceState s in services)
                Console.WriteLine($"  {s.Service,-12} {s.State}{(s.Health.Length > 0 ? $", {s.Health}" : "")}{(!s.Running ? $" (exit {s.ExitCode})" : "")}");
            if (state == "stopped")
                Console.WriteLine(notAccepted is null ? "  Nothing runs. Start it with `queuey server start`; the data is kept." : "  Nothing runs; the data is kept.");
            else if (folder.State is not null)
            {
                Console.WriteLine($"  console {ports.ConsoleUrl} · ingress {ports.IngressUrl} · MCP {ports.ApiUrl}/mcp");
                if (LocalDeveloper.Read(folder) is { } developer)
                    Console.WriteLine($"  sign in as {developer.Email}, " +
                                      (developer.PasswordChosen ? "with the password you chose" : $"password in {folder.File(ServerFolder.DeveloperFile)}") +
                                      (AppKeyRecord.Read(folder) is null ? "" : "; `queuey server key` gives the installation's key"));
            }
            foreach (string line in LicenseLines(license))
                Console.WriteLine(line);
            if (notAccepted is not null)
                Console.WriteLine($"  {ServerFolder.TermsName} ({notAccepted}) have not been accepted for this installation, so " +
                                  $"`queuey server start` refuses to start it. Read them at {ServerFolder.TermsUrl}, then set " +
                                  $"{ServerFolder.AcceptTermsVariable}={notAccepted} in {folder.File(ServerFolder.EnvFileName)}.");
        }
        return state == "running" ? ExitCodes.Success : ExitCodes.RuntimeError;
    }

    // Samme ordlyd som serverens egen `license`-utskrift, så det operatøren ser i status og i containeren, er det samme.
    // Teksten kommer fra serveren og vises i en terminal, så kontrolltegn fjernes.
    //
    // entitlementOnly er visningen `queuey server license` (produkteier, 2026-12-07): første linje sier hva lisensen gir, og
    // ikke om installasjonen er fryst. Svaret er kommandoens egen telling, ikke tilstanden den kjørende serveren står i, så
    // «frozen» der ville vært en påstand om serveren som svaret ikke dekker. Grunnen står, og linjen etter volumet sier at
    // serveren kan være fryst til neste døgntelling.
    internal static IEnumerable<string> LicenseLines(LicenseAnswer answer, bool entitlementOnly = false)
    {
        if (answer.License is not { } license)
        {
            yield return $"License: {answer.Unavailable}";
            yield break;
        }

        string Clean(string? text) => Text.Line(text ?? "");
        string state = license.State switch
        {
            "frozen" => entitlementOnly ? "" : ", frozen",
            "grace" => license.GraceEndsAt is { } ends
                ? string.Create(CultureInfo.InvariantCulture, $", expired, counts until {ends:yyyy-MM-dd}")
                : ", expired",
            _ => "",
        };
        yield return $"{(entitlementOnly ? "License entitlement" : "License")}: {Clean(license.Plan)}{state}"
                     + (license.Reason is null ? "" : $". {Clean(license.Reason)}");
        if (license.LicenseId is not null)
            yield return $"  {Clean(license.LicenseId)} for {Clean(license.Customer)} ({Clean(license.Environment)})" +
                         (license.ExpiresAt is { } expires ? string.Create(CultureInfo.InvariantCulture, $", expires {expires:yyyy-MM-dd}") : "");

        string received = license.ReceivedLastDays is { } count
            ? string.Create(CultureInfo.InvariantCulture, $"{count:N0} received events")
            : "not counted yet";
        string limit = license.ReceivedLimit is { } most
            ? string.Create(CultureInfo.InvariantCulture, $"of {most:N0} covered")
            : license.UnlimitedUntil is { } until && until > DateTimeOffset.UtcNow
                ? string.Create(CultureInfo.InvariantCulture, $"with no limit until {until:yyyy-MM-dd}")
                : "with no limit";
        yield return $"  Volume over {license.VolumeWindowDays ?? 30} days: {received}, {limit}";
        // Samme vilkår som serveren: bare når et volum er telt og en grense gjelder.
        if (entitlementOnly && license is { ReceivedLastDays: not null, ReceivedLimit: not null })
            yield return ServerLicenseCommand.CountedJustNow;
        // Som serverens linje, rett over aktiveringskoden; bare når serveren har registrert en aksept.
        if (license is { TermsVersion: { } terms, TermsAcceptedAt: { } accepted })
            yield return string.Create(CultureInfo.InvariantCulture,
                $"  {ServerFolder.TermsName} {Clean(terms)}, accepted {accepted.UtcDateTime:yyyy-MM-dd HH:mm} UTC");
        yield return license.ActivationCode is { } code
            ? $"  Activation code: {Clean(code)}"
            : "  No activation code yet: the installation gets its id when migrate has run.";
    }

    // ── logs ────────────────────────────────────────────────────────────

    private static async Task<int> LogsAsync(ServerFolder folder, ArgMap map, CancellationToken ct)
    {
        folder.RequirePackage();
        var args = new List<string> { "logs" };
        if (map.Has("follow")) args.Add("--follow");
        if (map.Has("timestamps")) args.Add("--timestamps");
        args.AddRange(new[] { "--tail", map.Get("tail") ?? "200" });
        if (map.Get("since") is { } since) args.AddRange(new[] { "--since", since });
        args.AddRange(map.Positionals);
        DockerResult logs = await ServerDocker.ComposeToTerminalAsync(folder.Path, ct, args.ToArray());
        return logs.ExitCode == 0 ? ExitCodes.Success : ExitCodes.RuntimeError;
    }

    // ── stop ────────────────────────────────────────────────────────────

    private static async Task<int> StopAsync(ServerFolder folder, ArgMap map, CancellationToken ct)
    {
        folder.RequirePackage();
        // En installasjon skal kunne stoppes, og dataene slettes, også uten aksepten (2026-12-08). Kan ikke Compose lese mappen
        // ved stop, gir vakten prosjektet den sjekket, og stop kjøres med det. Sletting gir Compose variabelen i miljøet til
        // config og down, ikke i .env, så ingenting blir akseptert.
        bool deleting = map.Has("delete-data");
        string? project = await Installation.GuardAsync(folder, ct, deleting ? GuardFor.DeletingData : GuardFor.Stopping);
        if (!deleting)
        {
            DockerResult stopped = await ServerDocker.ComposeToTerminalAsync(folder.Path, ct,
                project is null ? new[] { "stop" } : new[] { "-p", project, "stop" });
            if (stopped.ExitCode != 0)
                return CliErrors.Write(false, "stop_failed", "docker compose stop failed.", null, status: null, ExitCodes.RuntimeError, "Error");
            Console.WriteLine("Stopped. The data is kept; `queuey server start` starts it again.");
            return ExitCodes.Success;
        }

        // Sletting må bes om (planen for 4.8): --delete-data, og så et ja. I en terminal skrives ordet; uten en må --yes stå.
        string what = $"every queue, event, account and secret of the installation in {folder.Path}";
        if (!map.Has("yes"))
        {
            if (!IsTerminal())
                return CliErrors.Usage(map, "confirmation_required", $"--delete-data deletes {what}, and nothing asks again without a terminal.",
                    "Add --yes to delete it. Take a backup first with `docker compose run --rm backup` in the folder, if you may want it back.");
            Console.Write($"This deletes {what}. It cannot be undone. Type delete to go on: ");
            if (ReadLine()?.Trim() != "delete")
            {
                Console.WriteLine("Nothing was deleted.");
                return ExitCodes.Usage;
            }
        }

        // Hvilke av installasjonens volumer som finnes, sjekkes før down: finnes ingen, er det ingen data å slette, og det sies.
        if (await Installation.DataVolumesAsync(folder, ct) is not { } before)
            return CliErrors.Write(false, "delete_unverified",
                $"Whether the installation in {folder.Path} has data volumes could not be checked, so nothing was stopped or deleted.",
                "Check that `docker volume ls` answers, and run `queuey server stop --delete-data` again.", status: null, ExitCodes.RuntimeError, "Error");

        DockerResult down = await ServerDocker.ComposeToTerminalAsync(folder.Path, Installation.DeletingDataEnvironment, ct,
            "down", "--volumes", "--remove-orphans");
        if (down.ExitCode != 0)
            return CliErrors.Write(false, "delete_failed", "docker compose down --volumes failed.", null, status: null, ExitCodes.RuntimeError, "Error");
        // down kjøres også når ingen volumer fantes, så det som kjørte i prosjektet, stoppes som før. Exit 0: en ny kjøring etter
        // en vellykket sletting skal ikke feile i et skript.
        if (before.There.Count == 0)
        {
            Console.WriteLine($"No data volumes were found for the installation in {folder.Path} as the project '{before.Project}', so no data was deleted." +
                              KeptFiles(folder));
            Console.WriteLine("If the installation was started under another project name, write COMPOSE_PROJECT_NAME=<name> in .env in the folder " +
                              "and run `queuey server stop --delete-data` again.");
            return ExitCodes.Success;
        }
        // down ender med 0 også når et volum er i bruk og står igjen; dataene er slettet først når volumene er borte.
        IReadOnlyList<string>? left = (await Installation.DataVolumesAsync(folder, ct))?.There;
        if (left is null)
            return CliErrors.Write(false, "delete_unverified",
                "docker compose down --volumes ended without an error, but whether the installation's volumes are gone could not be checked. " +
                $"{ServerFolder.DeveloperFile} and {ServerFolder.AppKeyFile} in the folder were kept.",
                "See what is left with `docker volume ls`, and run `queuey server stop --delete-data` again.", status: null, ExitCodes.RuntimeError, "Error");
        if (left.Count > 0)
            return CliErrors.Write(false, "volumes_remain",
                $"docker compose down --volumes ended without an error, but these volumes of the installation in {folder.Path} are still there: " +
                $"{string.Join(", ", left)}. A container outside the installation may still use them. " +
                $"{ServerFolder.DeveloperFile} and {ServerFolder.AppKeyFile} in the folder were kept.",
                $"See which containers use them with `docker ps -a --filter volume={left[0]}`, remove those, and run " +
                "`queuey server stop --delete-data` again.", status: null, ExitCodes.RuntimeError, "Error");
        // Personen og nøkkelen fantes bare i dataene som nå er borte.
        foreach (string gone in new[] { ServerFolder.DeveloperFile, ServerFolder.AppKeyFile })
            if (File.Exists(folder.File(gone)))
                File.Delete(folder.File(gone));
        Console.WriteLine($"Deleted the data. The folder {folder.Path} keeps its configuration; `queuey server start` makes a new, empty installation from it.");
        return ExitCodes.Success;
    }

    // De lokale filene som står i mappen, som en setning etter meldingen; tom når ingen står der.
    private static string KeptFiles(ServerFolder folder)
    {
        string[] kept = new[] { ServerFolder.DeveloperFile, ServerFolder.AppKeyFile }.Where(f => File.Exists(folder.File(f))).ToArray();
        return kept.Length switch
        {
            0 => "",
            1 => $" {kept[0]} in the folder was kept.",
            _ => $" {kept[0]} and {kept[1]} in the folder were kept.",
        };
    }

    // ── upgrade ─────────────────────────────────────────────────────────

    private static async Task<int> UpgradeAsync(ServerFolder folder, ArgMap map, CancellationToken ct)
    {
        folder.RequirePackage();
        string version = RequireVersion(map);
        RequireTermsValue(map);
        string? current = folder.Version;
        if (current == version)
            return CliErrors.Usage(map, "same_version", $"The installation already runs {version}.", "Start it with `queuey server start`.");

        await Installation.GuardAsync(folder, ct);

        // Pakken for den nye versjonen hentes før noe endres, så en versjon som ikke finnes, endrer ingenting.
        string extracted = await ServerFolder.ExtractPackageAsync(version, Console.Error.WriteLine, ct);
        string? backups;
        try
        {
            // Krever den nye pakken en vilkårsversjon .env ikke godtar, spørres det før noe endres: et nei endrer ingenting,
            // heller ikke en backup.
            string? terms = ServerFolder.TermsVersionIn(extracted);
            bool newTerms = terms is not null && folder.AcceptedTerms != terms;
            if ((newTerms || (terms is not null && map.Has("accept-terms"))) && !AcceptTerms(map, terms!, "Nothing was upgraded.", upgrading: true))
            {
                Console.WriteLine($"{ServerFolder.TermsName} ({terms}) were not accepted. Nothing was upgraded, and the installation is as it was. " +
                                  $"Read them at {ServerFolder.TermsUrl}, then run queuey server upgrade --version {version} again and type accept.");
                return ExitCodes.Usage;
            }

            // 1. Backup, som README-en sier: det er veien tilbake. Backup-tjenesten trenger Postgres, og compose run starter den.
            //    Hvor den havner, leses før pakken byttes, fra den samme konfigurasjonen backupen kjører med.
            backups = await BackupFolderAsync(folder, ct);
            Console.Error.WriteLine($"Backing up {current ?? "the installation"} first …");
            DockerResult backup = await ServerDocker.ComposeToTerminalAsync(folder.Path, ct, "run", "--rm", "backup");
            if (backup.ExitCode != 0)
                return CliErrors.Write(false, "backup_failed", "The backup failed, so nothing was upgraded.",
                    "See the output above. The installation is as it was.", status: null, ExitCodes.RuntimeError, "Error");

            // 2. Aksepten skrives i .env før compose.yaml byttes: den nye compose.yaml krever linjen, og uten den kan Compose
            //    ikke lese mappen, så status og stop ville feilet.
            if (newTerms)
                folder.AcceptTerms(terms!);

            // 3. Pakkefilene byttes; installasjonens egne (.env, hemmeligheter, override, lisens, backups) står.
            IReadOnlyList<string> previous = folder.State?.PackageFiles ?? Array.Empty<string>();
            IReadOnlyList<string> files = folder.WritePackage(extracted);
            foreach (string gone in previous.Except(files, StringComparer.Ordinal))
                if (folder.Inside(gone) is { } path && File.Exists(path))
                    File.Delete(path);
            folder.SetVersion(version);
            if (folder.State is { } state)
                folder.WriteState(state with { Version = version, PackageFiles = files });
        }
        finally
        {
            ServerFolder.TryDelete(extracted);
        }

        // 4. Hva den nye versjonen gjør med databasene, og hva tilbake betyr etterpå. Endrer ingenting.
        Console.WriteLine();
        Console.WriteLine($"What {version} will do to the databases:");
        DockerResult plan = await ServerDocker.ComposeToTerminalAsync(folder.Path, ct, "run", "--rm", "migrate", "migrate", "plan");
        // Serveren nektet (exit 5) før noe ble migrert; backupen er tatt, og pakken er byttet. Versjonen i teksten er pakkens
        // (terms-version), den eneste CLI-en kjenner. Har pakken en, står den alt i .env her (steg 2), så serveren krever en
        // annen enn pakken sier, eller Compose fikk en annen verdi enn .env-ens. Den serveren krever, står i dens egen linje over.
        if (plan.ExitCode == Installation.TermsRefusedExitCode)
        {
            string? required = folder.TermsVersion;
            return CliErrors.Write(false, "terms_not_accepted",
                $"Queuey {version} is in place, but {ServerFolder.TermsName}{(required is null ? "" : $" ({required})")} have not been accepted " +
                $"for this installation, so it was not started and the databases were not migrated. " +
                (backups is not null
                    ? $"The backup is in {backups}."
                    : "The backup was taken; it is where the backup service in the installation's Compose files mounts /backups " +
                      $"(by default {folder.File("backups")})."),
                $"Read the terms at {ServerFolder.TermsUrl}, then set {ServerFolder.AcceptTermsVariable}=" +
                $"{required ?? "<the version migrate plan named above>"} in .env and run queuey server start.",
                status: null, ExitCodes.Configuration, "Config error");
        }
        if (plan.ExitCode != 0)
            return CliErrors.Write(false, "plan_failed", $"migrate plan failed with {version}, so it was not started.",
                $"The package files and QUEUEY_VERSION are {version}'s now. Go back by restoring the backup in backups/ (see README.md), " +
                "or fix what the plan says and run `queuey server start`.", status: null, ExitCodes.RuntimeError, "Error");

        // 5. Start, som `start`: migreringene kjøres før serveren.
        Console.WriteLine();
        await Installation.UpAsync(folder, Console.Error.WriteLine, ct);
        return await AfterStartAsync(folder, testDelivery: !map.Has("no-test"), ct);
    }

    // Hvor backup-tjenesten skriver, slik Compose leser mappen: det som er montert på /backups. Pakkens compose.yaml sier
    // ./backups, men en compose.override.yaml eller COMPOSE_FILE kan flytte den, og meldingen skal vise der backupen faktisk
    // ligger. Tjenesten står i profilen backup, så den nevnes ved navn; ellers tar ikke `config` den med. Svarer ikke Compose
    // med en montering, er plasseringen ukjent (null), og meldingen påstår ingen.
    private static async Task<string?> BackupFolderAsync(ServerFolder folder, CancellationToken ct)
    {
        DockerResult config = await ServerDocker.ComposeAsync(folder.Path, ct, "config", "--format", "json", "backup");
        if (config.ExitCode == 0)
        {
            try
            {
                using JsonDocument effective = JsonDocument.Parse(config.Stdout);
                if (effective.RootElement.TryGetProperty("services", out JsonElement services)
                    && services.TryGetProperty("backup", out JsonElement backup)
                    && backup.TryGetProperty("volumes", out JsonElement volumes) && volumes.ValueKind == JsonValueKind.Array)
                    foreach (JsonElement volume in volumes.EnumerateArray())
                    {
                        string source = LocalWorkspace.Str(volume, "source");
                        if (LocalWorkspace.Str(volume, "target") != "/backups" || source.Length == 0)
                            continue;
                        if (LocalWorkspace.Str(volume, "type") == "bind")
                            return source;
                        // Et navngitt volum heter i Docker det som står under volumes på toppnivå (med prosjektets prefiks).
                        string name = effective.RootElement.TryGetProperty("volumes", out JsonElement named) && named.TryGetProperty(source, out JsonElement declared)
                            ? LocalWorkspace.Str(declared, "name")
                            : "";
                        return $"the Docker volume {(name.Length > 0 ? name : source)}";
                    }
            }
            catch (JsonException)
            {
            }
        }
        return null;
    }
}
