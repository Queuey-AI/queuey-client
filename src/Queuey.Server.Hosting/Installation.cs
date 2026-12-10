using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Queuey.Client;

namespace Queuey.Server.Hosting;

/// <summary>One service, as <c>docker compose ps</c> reports it.</summary>
internal sealed record ServiceState(string Service, string State, string Health, int ExitCode)
{
    public bool Running => State == "running";

    /// <summary>A service that runs once and is done, as setup and migrate are when they ended with 0.</summary>
    public bool Completed => State == "exited" && ExitCode == 0;

    /// <summary>Running, and healthy or without a health check.</summary>
    public bool Healthy => Running && Health is "healthy" or "";
}

/// <summary>
/// The steps a local installation goes through, shared by <c>queuey server</c> and <see cref="QueueyServer"/>: make the
/// folder, check it is this folder's own and for this machine only, start it, and wait until it is healthy. Every failure
/// throws <see cref="QueueyConfigurationException"/> (the folder or the machine must change) or <see cref="QueueyException"/>.
/// </summary>
internal static class Installation
{
    /// <summary>The services that run once and exit.</summary>
    public static readonly string[] OneShot = { "setup", "migrate", "keycloak-db" };

    /// <summary>How long to wait between looks while services start. A seam: the tests do not wait.</summary>
    internal static TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>
    /// A variable of this process's environment, which <c>docker compose</c> inherits and prefers to <c>.env</c>. A seam: the
    /// tests set their own.
    /// </summary>
    internal static Func<string, string?> ProcessVariable { get; set; } = Environment.GetEnvironmentVariable;

    // Formen Compose godtar for et prosjektnavn.
    private static readonly Regex ProjectNameShape = new("^[a-z0-9][a-z0-9_-]*$", RegexOptions.CultureInvariant);

    /// <summary>The exit code of <c>setup</c>, <c>migrate</c> and <c>serve</c> when the terms are not accepted.</summary>
    public const int TermsRefusedExitCode = 5;

    // Tjenestene som kjører serverimaget, og som nekter å starte uten aksepten.
    private static readonly string[] TermsGated = { "setup", "migrate", "server" };

    /// <summary>
    /// Makes an installation for this machine only in a new or empty folder: the package of <paramref name="version"/> from
    /// its image, the local <c>.env</c> and override, the console's client secret, and the state. Starts nothing.
    /// </summary>
    /// <param name="email">The first person's email, asked for once the terms are accepted.</param>
    /// <param name="acceptTerms">
    /// Asked with the version of the terms the package requires, before anything is written: true accepts them for the
    /// installation, false writes nothing. It may throw to say why it cannot answer. Null when nobody can be asked: the
    /// package is then refused, and nothing is written. A package without <c>terms-version</c>, from before the terms, is
    /// refused either way.
    /// </param>
    /// <returns>False when the terms were not accepted and nothing was written.</returns>
    public static async Task<bool> InitAsync(ServerFolder folder, string version, LocalPorts ports, Func<string> email,
        Func<string, bool>? acceptTerms, Action<string>? log, CancellationToken ct)
    {
        if (folder.HasPackage)
            throw new QueueyConfigurationException($"{folder.Path} already holds an installation ({ServerFolder.ComposeFile} is there).");
        // Bare en ny eller tom mappe: --dir . i en repo-rot ville ellers skrevet over README.md og docs/ (security review av 4.8).
        if (!folder.IsMissingOrEmpty)
            throw new QueueyConfigurationException($"{folder.Path} is not empty, and an installation is made only in a new or empty folder.");

        // Volumer fra en tidligere installasjon i samme mappe ville blitt tatt i bruk av den nye, med gamle hemmeligheter.
        string project = ServerFolder.ProjectNameFor(folder.Path);
        DockerResult volumes = await ServerDocker.DockerAsync(ct, "volume", "ls", "--quiet", "--filter", $"label=com.docker.compose.project={project}");
        if (volumes.ExitCode == 0 && volumes.Stdout.Trim().Length > 0)
            throw new QueueyConfigurationException($"Docker still has the volumes of an earlier installation in {folder.Path} (project {project}).")
            {
                SuggestedAction = $"Remove them with `docker volume rm {string.Join(" ", volumes.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))}` " +
                                  "if that data may go, or choose another folder.",
            };

        string extracted = await ServerFolder.ExtractPackageAsync(version, log, ct);
        try
        {
            // Vilkårene godtas før noe skrives (2026-12-07): versjonen står i pakken, så den hentes først, og et nei etterlater
            // ingen mappe. En pakke uten terms-version er fra før vilkårene og settes ikke opp som en ny installasjon
            // (2026-12-08); en mappe som alt finnes, startes og oppgraderes som før, for de går ikke hit.
            string terms = ServerFolder.TermsVersionIn(extracted) ?? throw ReleasedBeforeTheTerms(version);

            // Oppstart fra Aspire og kode (QueueyServer), der ingen kan svare: mappen er ikke laget, og ingen container er startet.
            if (acceptTerms is null)
                throw new QueueyConfigurationException(
                    $"{ServerFolder.TermsName} ({terms}) have not been accepted, and Queuey {version} requires them. " +
                    "This startup path cannot collect acceptance, so Queuey was not set up and no server was started.")
                {
                    SuggestedAction = $"Read them at {ServerFolder.TermsUrl}, then run queuey server init --version {version} once, " +
                                      "which asks, and start again.",
                };
            if (!acceptTerms(terms))
                return false;
            string developer = email();

            folder.CreatePrivate();
            IReadOnlyList<string> files = folder.WritePackage(extracted);
            File.WriteAllText(folder.File(ServerFolder.EnvFileName), ServerFolder.LocalEnv(version, ports, project, terms));
            File.WriteAllText(folder.File(ServerFolder.OverrideFile), ServerFolder.LocalOverride + "\n");
            ServerFolder.WriteForContainers(folder.File(ServerFolder.ClientSecretFile), ServerFolder.RandomHex(32) + "\n");
            folder.WriteState(new ServerState(version, ports, files, developer));
            return true;
        }
        finally
        {
            ServerFolder.TryDelete(extracted);
        }
    }

    /// <summary>The first version whose package names the terms it requires (<c>terms-version</c>).</summary>
    public const string FirstVersionWithTerms = "1.0.1";

    /// <summary>The error for a package without <c>terms-version</c>, which is not set up as a new installation.</summary>
    public static QueueyConfigurationException ReleasedBeforeTheTerms(string version) => new(
        $"Queuey {version} cannot be set up as a new installation: it was released before the {ServerFolder.TermsName}. " +
        $"Use version {FirstVersionWithTerms} or later. Queuey was not set up.");

    /// <summary>
    /// The version of the terms the installation's package requires, when <c>.env</c> does not accept exactly that version;
    /// null when it does, or when the package requires none.
    /// </summary>
    public static string? TermsNotAcceptedFor(ServerFolder folder)
        => folder.TermsVersion is { } required && folder.AcceptedTerms != required ? required : null;

    /// <summary>
    /// The error before any <c>docker compose</c> call, when the package requires a version of the terms <c>.env</c> does not
    /// accept: nothing was run, and what runs is as it was.
    /// </summary>
    // Den er sann fordi den bare kastes før et Compose-kall mot installasjonen; den gamle veien, der Compose har feilet, har
    // sin egen tekst under (RequireTermsAccepted).
    public static QueueyConfigurationException TermsNotAcceptedBeforeCompose(ServerFolder folder, string required) => new(
        $"{ServerFolder.TermsName} ({required}) have not been accepted for the installation in {folder.Path}, so the docker compose " +
        "command was not run. Services that were already running are unchanged.")
    {
        SuggestedAction = $"Read the terms at {ServerFolder.TermsUrl}, then set {ServerFolder.AcceptTermsVariable}={required} in " +
                          $"{folder.File(ServerFolder.EnvFileName)} and run the command again.",
    };

    /// <summary>
    /// The error before any <c>docker compose</c> call, when <c>.env</c> accepts the version the package requires but this
    /// process's environment has another <c>QUEUEY_ACCEPT_TERMS</c>, which Compose would use instead.
    /// </summary>
    public static QueueyConfigurationException TermsOverriddenByTheEnvironment(ServerFolder folder, string required) => new(
        $"{ServerFolder.AcceptTermsVariable} in the environment this command runs in is not {required}, the version of the {ServerFolder.TermsName} " +
        $"the installation in {folder.Path} requires, and Docker Compose uses it instead of the one in .env. The docker compose command " +
        "was not run. Services that were already running are unchanged.")
    {
        SuggestedAction = $"Unset {ServerFolder.AcceptTermsVariable} in that environment, or set it to {required}, and run the command again.",
    };

    /// <summary>
    /// The environment of the Compose calls that delete the data (<c>config</c> and <c>down --volumes</c>): the acceptance
    /// variable set to a value that names no version of the terms. Compose cannot read a <c>compose.yaml</c> that requires the
    /// variable without one, and <c>down</c> starts nothing, so the value is only read, never accepted.
    /// </summary>
    // Vedtatt 2026-12-08: en installasjon kan stoppes og dataene slettes uten aksepten. Verdien skrives ikke til .env, og den
    // er ingen versjon, så en tjeneste som likevel fikk den, ville nektet å starte (exit 5).
    public static readonly IReadOnlyDictionary<string, string> DeletingDataEnvironment =
        new Dictionary<string, string>(StringComparer.Ordinal) { [ServerFolder.AcceptTermsVariable] = "not-accepted" };

    /// <summary>
    /// Throws when the installation's package requires a version of the terms that <c>.env</c> does not accept, with which
    /// version and where to read it. For a compose call that failed: without the line, Compose cannot read the package at all.
    /// </summary>
    public static void RequireTermsAccepted(ServerFolder folder, string what)
    {
        if (TermsNotAcceptedFor(folder) is { } required)
            throw TermsNotAccepted(folder, required,
                $"The installation in {folder.Path} has not accepted the {ServerFolder.TermsName}, version {required}, which its package requires, " +
                $"so docker compose cannot read it. {what}");
    }

    /// <summary>The error for a service that exited because the terms are not accepted (exit code 5).</summary>
    public static QueueyConfigurationException TermsRefused(ServerFolder folder, string service)
        => TermsNotAccepted(folder, folder.TermsVersion,
            $"{service} did not start: the installation has not accepted the {ServerFolder.TermsName}" +
            (folder.TermsVersion is { } required ? $", version {required}" : "") + ", which this server version requires. The data is untouched.");

    private static QueueyConfigurationException TermsNotAccepted(ServerFolder folder, string? required, string message) => new(message)
    {
        SuggestedAction = $"Read them at {ServerFolder.TermsUrl}, then set {ServerFolder.AcceptTermsVariable}=" +
                          (required ?? $"<the version in {ServerFolder.TermsVersionFile}>") +
                          $" in {folder.File(ServerFolder.EnvFileName)} and run `queuey server start` again.",
    };

    /// <summary>
    /// Before anything that starts, stops or deletes: the folder's Compose project must be this folder's alone, and a folder
    /// init made must still publish every port on 127.0.0.1 only. Throws with what is wrong. To start, the terms the package
    /// requires must be accepted too; that is checked before any Compose call. To stop, and to delete the data, they need not
    /// be: deleting reads the folder with <see cref="DeletingDataEnvironment"/>.
    /// To start or upgrade a folder whose <c>.env</c> names its project, Compose must read the folder as that project, and
    /// <c>COMPOSE_FILE</c> in the environment must not differ from <c>.env</c>.
    /// To delete: <c>COMPOSE_ENV_FILES</c> must not be set in the environment, and <c>COMPOSE_FILE</c> there must not differ
    /// from <c>.env</c>; <c>.env</c> must name the project, and Compose must read the folder as it. Every volume
    /// <c>down --volumes</c> would remove must be named after that project, and no container made from the folder may be in
    /// another project.
    /// </summary>
    /// <returns>
    /// The project to give Compose with <c>-p</c> when it cannot read the folder and stop runs by the containers' labels; null
    /// when Compose reads the folder itself.
    /// </returns>
    // Security review av 4.8 (2026-11-12): pakken heter `queuey`, så to mapper delte prosjekt, og --delete-data kunne slettet
    // den andres data. Og at installasjonen er lokal, hviler på at Compose leser override-filen og forstår !override; det
    // sjekkes i konfigurasjonen Compose faktisk bruker.
    // Vilkårene først (2026-12-08): med en annen verdi enn pakken krever gjenskapte `up` setup, migrate og server, som nektet
    // (exit 5), og en server som kjørte, kom ikke opp igjen. Så start og upgrade nekter før Compose kalles, også når verdien
    // Compose ville brukt, kommer fra prosessens miljø og ikke fra .env.
    public static async Task<string?> GuardAsync(ServerFolder folder, CancellationToken ct, GuardFor purpose = GuardFor.Starting)
    {
        folder.RequirePrivate();
        string? notAccepted = TermsNotAcceptedFor(folder);
        if (notAccepted is not null && purpose == GuardFor.Starting)
            throw TermsNotAcceptedBeforeCompose(folder, notAccepted);
        if (purpose == GuardFor.Starting && folder.TermsVersion is { } required
            && ProcessVariable(ServerFolder.AcceptTermsVariable) is { } inherited && inherited != required)
            throw TermsOverriddenByTheEnvironment(folder, required);

        // Sletting leser mappen med samme miljø som down kjøres med, så prosjektet som sjekkes, er det som slettes.
        DockerResult config = purpose == GuardFor.DeletingData
            ? await ServerDocker.ComposeAsync(folder.Path, DeletingDataEnvironment, ct, "config", "--format", "json")
            : await ServerDocker.ComposeAsync(folder.Path, ct, "config", "--format", "json");
        if (config.ExitCode != 0)
        {
            // Uten linjen kan ikke Compose lese compose.yaml, men stop finner containerne etter etikettene med prosjektet gitt
            // med -p (Compose kaller det label-based mode). Navnet som sjekkes, er det som brukes. Portene sjekkes ikke: stop
            // publiserer ingen.
            if (purpose == GuardFor.Stopping && notAccepted is not null && LabelProject(folder) is { } named)
            {
                await RequireOwnProjectAsync(folder, named, ct);
                return named;
            }
            // Sletting har gitt Compose variabelen, så da er det ikke aksepten som mangler.
            if (purpose != GuardFor.DeletingData)
                RequireTermsAccepted(folder, "Nothing was started, stopped or deleted.");
            throw new QueueyConfigurationException($"docker compose cannot read the installation in {folder.Path}: {ServerDocker.Detail(config)}")
            {
                SuggestedAction = "Run `docker compose config` in the folder to see what is wrong.",
            };
        }
        using JsonDocument effective = JsonDocument.Parse(config.Stdout);
        string project = effective.RootElement.GetProperty("name").GetString()!;
        if (purpose == GuardFor.DeletingData)
        {
            RequireOwnVolumes(folder, project, effective.RootElement);
            await RequireNoOtherProjectHereAsync(folder, project, ct);
        }
        else if (purpose == GuardFor.Starting)
            RequireNamedProject(folder, project);
        await RequireOwnProjectAsync(folder, project, ct);

        if (folder.State is null)
            return null;
        if (effective.RootElement.TryGetProperty("services", out JsonElement services))
            foreach (JsonProperty service in services.EnumerateObject())
                if (service.Value.TryGetProperty("ports", out JsonElement ports))
                    foreach (JsonElement port in ports.EnumerateArray())
                        if (!port.TryGetProperty("host_ip", out JsonElement ip) || ip.GetString() != "127.0.0.1")
                            throw new QueueyConfigurationException(
                                $"{service.Name} publishes port {(port.TryGetProperty("published", out JsonElement p) ? p.ToString() : "?")} on more than 127.0.0.1, " +
                                "so the installation is no longer one for this machine only. Nothing was started.")
                            {
                                SuggestedAction = $"Restore {ServerFolder.OverrideFile} as init wrote it, and check that COMPOSE_FILE is not set. " +
                                                  "An installation for other people is set up from .env.example, without queuey server.",
                            };
        return null;
    }

    // Prosjektet stop kan gi Compose med -p når Compose ikke kan lese mappen: navnet .env gir, i den formen Compose godtar.
    // Har prosessens miljø et annet COMPOSE_PROJECT_NAME, er det ikke kjent hvilket prosjekt Compose ellers ville valgt, og
    // da gis ingen (security review 2026-12-08: et navn fra skallet kunne fått stop til å treffe et annet prosjekt).
    private static string? LabelProject(ServerFolder folder)
    {
        if (folder.ComposeProjectName is not { } named || !ProjectNameShape.IsMatch(named))
            return null;
        return ProcessVariable("COMPOSE_PROJECT_NAME") is { } inherited && inherited != named ? null : named;
    }

    // Variablene i prosessens miljø som får Compose til å lese noe annet enn mappens egne filer og .env (prøvd mot Compose 5.8,
    // 2026-12-09): COMPOSE_PROJECT_NAME vinner over .env, COMPOSE_FILE gir en annen mappes fil, og COMPOSE_ENV_FILES erstatter .env.
    private static readonly string[] ComposeSourceVariables = { "COMPOSE_PROJECT_NAME", "COMPOSE_FILE", "COMPOSE_ENV_FILES" };

    // Sletting fjerner volumer, og et prosjekt kan ha volumer uten containere, så vakten over containerne holder ikke alene
    // (security review 2026-12-08, rettet før 1.0.1): med COMPOSE_PROJECT_NAME=myapp i skallet og myapp tatt ned uten -v slapp
    // vakten gjennom, og down --volumes slettet myapps volumer. Sjekkene:
    // - En av variablene over i miljøet nektes, når .env ikke har samme verdi; COMPOSE_ENV_FILES nektes alltid, for den
    //   bestemmer om .env leses i det hele tatt. Unntaket er COMPOSE_PROJECT_NAME når .env navngir prosjektet: da sjekkes
    //   navnet Compose faktisk bruker, under.
    // - .env skal navngi prosjektet (vedtatt 2026-12-10). init har skrevet navnet siden 1.0.0; en mappe satt opp for hånd fra
    //   .env.example har det ikke, og der kan ingen si sikkert hvilket prosjekt installasjonen kjører som: uten navnet leste
    //   Compose den som pakkens queuey, og down fant ingenting eller en annen mappes data (tredje runde av reviewen).
    // - Compose skal lese mappen som prosjektet .env navngir.
    // - Hvert volum down fjerner (alle som ikke er external), skal hete <prosjekt>_<nøkkel>. Det dekker en override med
    //   volumes.<x>.name.
    private static void RequireOwnVolumes(ServerFolder folder, string project, JsonElement effective)
    {
        string? named = folder.ComposeProjectName;
        foreach (string variable in ComposeSourceVariables)
        {
            if (ProcessVariable(variable) is not { Length: > 0 } value || (variable == "COMPOSE_PROJECT_NAME" && named is not null))
                continue;
            // Navnet fra skallet kan være installasjonens eget, når den ble startet med det (tredje runde av reviewen): da skal
            // rådet ikke bare si «fjern det», for uten det leser Compose mappen som et annet prosjekt og finner ingen av dataene.
            if (variable == "COMPOSE_ENV_FILES" || folder.ComposeVariable(variable) != value)
                throw ForeignVolumes(
                    $"{variable} is set in the environment this command runs in, and Docker Compose uses it instead of what the installation in " +
                    $"{folder.Path} sets itself, so deleting the data could delete another project's volumes or leave the installation's own.",
                    variable == "COMPOSE_PROJECT_NAME"
                        ? $"If '{value}' is the project this installation runs as, write COMPOSE_PROJECT_NAME={value} in .env in the folder. " +
                          "Otherwise unset COMPOSE_PROJECT_NAME in the environment this command runs in. Then run the command again. " +
                          "`docker compose config` in the folder shows what Compose reads."
                        : null);
        }
        if (named is null)
            throw new QueueyConfigurationException(
                $"The installation in {folder.Path} does not name its Docker Compose project in .env, so which volumes belong to it cannot be " +
                "determined. Nothing was stopped or deleted.")
            {
                SuggestedAction = $"Write COMPOSE_PROJECT_NAME=<name> in the .env file in {folder.Path}, using the project name the installation runs as, " +
                                  "then run the command again. Run " +
                                  $"`docker ps -a --filter label=com.docker.compose.project.working_dir={folder.Path}` to see which project its containers belong to.",
            };
        if (project != named)
            throw ForeignVolumes(
                $"Docker Compose reads the installation in {folder.Path} as the project '{project}', but its .env names '{named}', " +
                "so deleting the data could delete another project's volumes.");
        foreach (var (key, actual) in RemovableVolumes(effective, project))
            if (actual != $"{project}_{key}")
                throw ForeignVolumes(
                    $"The volume '{key}' of the installation in {folder.Path} is named '{actual}', not '{project}_{key}', " +
                    "so deleting the data could delete another project's volume.");

        QueueyConfigurationException ForeignVolumes(string why, string? action = null) => new(why + " Nothing was stopped or deleted.")
        {
            SuggestedAction = action ?? "Unset COMPOSE_PROJECT_NAME, COMPOSE_FILE and COMPOSE_ENV_FILES in the environment this command runs in. " +
                              $"Check that the .env and {ServerFolder.OverrideFile} files in {folder.Path} refer only to this installation and its volumes, " +
                              "then run the command again. " +
                              $"Run `docker compose config` in {folder.Path} to see the configuration Docker Compose will use.",
        };
    }

    // Containere Compose har laget fra denne mappen, i et annet prosjekt enn det config gir nå: installasjonen kjører som det
    // prosjektet, og down ville bommet på volumene dens (tredje runde av reviewen), som når en mappe init laget ble startet med
    // et annet COMPOSE_PROJECT_NAME i skallet av en CLI fra før start nektet det, eller for hånd med -p. working_dir-etiketten
    // er mappen også når navnet kom fra skallet (prøvd mot Compose 5.8, 2026-12-09).
    private static async Task RequireNoOtherProjectHereAsync(ServerFolder folder, string project, CancellationToken ct)
    {
        DockerResult here = await ServerDocker.DockerAsync(ct, "ps", "--all", "--filter", $"label=com.docker.compose.project.working_dir={folder.Path}",
            "--format", "{{.Label \"com.docker.compose.project\"}}");
        string? other = here.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(running => !string.Equals(running, project, StringComparison.Ordinal));
        if (other is not null)
            throw new QueueyConfigurationException(
                $"The installation in {folder.Path} has containers in the Compose project '{other}', but Docker Compose reads the folder as the " +
                $"project '{project}' now, so deleting the data would miss the installation's own volumes. Nothing was stopped or deleted.")
            {
                SuggestedAction = $"If '{other}' is the project this installation runs as, write COMPOSE_PROJECT_NAME={other} in .env in the folder, " +
                                  "and run the command again.",
            };
    }

    // Start og upgrade har samme navnekonflikt som sletting (security review 2026-12-08, andre runde): med COMPOSE_PROJECT_NAME=myapp
    // i skallet og myapp tatt ned laget `up -d` containere i prosjektet myapp som monterte myapps volumer med skrivetilgang, og
    // upgrade tok backup i feil prosjekt. Så navnet Compose bruker, og en COMPOSE_FILE fra skallet, sjekkes før noe startes.
    // Bare der .env navngir prosjektet (mapper init har laget): i en mappe satt opp for hånd kan skallets COMPOSE_PROJECT_NAME
    // være måten brukeren bevisst navngir prosjektet på, og de installasjonene skal ikke knekke i 1.0.1.
    private static void RequireNamedProject(ServerFolder folder, string project)
    {
        if (folder.ComposeProjectName is not { } named)
            return;
        if (ProcessVariable("COMPOSE_FILE") is { Length: > 0 } files && folder.ComposeVariable("COMPOSE_FILE") != files)
            throw ForeignProject(
                $"COMPOSE_FILE is set in the environment this command runs in, and Docker Compose uses it instead of what the installation in " +
                $"{folder.Path} sets itself, so starting it could use another project's containers and volumes.");
        if (project != named)
            throw ForeignProject(
                $"Docker Compose reads the installation in {folder.Path} as the project '{project}', but its .env names '{named}', " +
                "so starting it could use another project's containers and volumes.");

        static QueueyConfigurationException ForeignProject(string why) => new(why + " Nothing was started or changed.")
        {
            SuggestedAction = "Unset COMPOSE_PROJECT_NAME, COMPOSE_FILE and COMPOSE_ENV_FILES in the environment this command runs in, and run the command again. " +
                              "`docker compose config` in the folder shows what Compose reads.",
        };
    }

    // Volumene down --volumes fjerner, med nøkkel og navn: alle i den effektive konfigurasjonen som ikke er external. Uten name
    // gir Compose volumet prosjektets navn foran nøkkelen.
    private static IEnumerable<(string Key, string Name)> RemovableVolumes(JsonElement effective, string project)
    {
        if (!effective.TryGetProperty("volumes", out JsonElement volumes) || volumes.ValueKind != JsonValueKind.Object)
            yield break;
        foreach (JsonProperty volume in volumes.EnumerateObject())
        {
            if (volume.Value.ValueKind != JsonValueKind.Object)
                continue;
            if (volume.Value.TryGetProperty("external", out JsonElement external) && external.ValueKind is JsonValueKind.True or JsonValueKind.Object)
                continue;
            yield return (volume.Name, volume.Value.TryGetProperty("name", out JsonElement name) && name.GetString() is { } given ? given : $"{project}_{volume.Name}");
        }
    }

    /// <summary>
    /// The project Compose reads the folder as when deleting, and which of the volumes <c>down --volumes</c> would remove are
    /// there now, by name; null when that could not be checked.
    /// </summary>
    // Før down: finnes ingen av dem, er det ingen data å slette, og «Deleted the data.» ville vært usant (tredje runde av
    // reviewen). Etter down: Compose ender med 0 også når et volum ikke kunne fjernes fordi en container utenfor prosjektet
    // bruker det; det står da «Resource is still in use», og volumet står igjen (prøvd mot Compose 5.8, 2026-12-09). Navnene
    // kommer fra config, som vakten har godkjent, med samme miljø som down får.
    public static async Task<(string Project, IReadOnlyList<string> There)?> DataVolumesAsync(ServerFolder folder, CancellationToken ct)
    {
        DockerResult config = await ServerDocker.ComposeAsync(folder.Path, DeletingDataEnvironment, ct, "config", "--format", "json");
        if (config.ExitCode != 0)
            return null;
        DockerResult listed = await ServerDocker.DockerAsync(ct, "volume", "ls", "--quiet");
        if (listed.ExitCode != 0)
            return null;
        var there = new HashSet<string>(listed.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), StringComparer.Ordinal);
        using JsonDocument effective = JsonDocument.Parse(config.Stdout);
        string project = effective.RootElement.GetProperty("name").GetString()!;
        return (project, RemovableVolumes(effective.RootElement, project).Select(v => v.Name).Where(there.Contains).ToList());
    }

    // Prosjektets containere skal alle høre til denne mappen.
    private static async Task RequireOwnProjectAsync(ServerFolder folder, string project, CancellationToken ct)
    {
        DockerResult owners = await ServerDocker.DockerAsync(ct, "ps", "--all", "--filter", $"label=com.docker.compose.project={project}",
            "--format", "{{.Label \"com.docker.compose.project.working_dir\"}}");
        string? other = owners.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(dir => !string.Equals(dir, folder.Path, StringComparison.Ordinal));
        if (other is not null)
            throw new QueueyConfigurationException(
                $"The Compose project '{project}' belongs to the installation in {other}, not to {folder.Path}. Nothing was started, stopped or deleted.")
            {
                SuggestedAction = $"Use `--dir {other}` for that installation. Two folders need two project names (COMPOSE_PROJECT_NAME in .env).",
            };
    }

    /// <summary>
    /// <c>docker compose up -d</c>, which waits for what the package requires itself: migrate done, the server healthy
    /// before the console. When migrate fails, up fails; its last lines go to the log.
    /// </summary>
    public static async Task UpAsync(ServerFolder folder, Action<string>? log, CancellationToken ct)
    {
        log?.Invoke($"Starting Queuey {folder.Version} in {folder.Path} …");
        DockerResult up = await ServerDocker.ComposeLoggedAsync(folder.Path, log, ct, "up", "-d");
        if (up.ExitCode == 0)
            return;

        DockerResult migrate = await ServerDocker.ComposeAsync(folder.Path, ct, "logs", "--no-color", "--tail", "20", "migrate");
        if (log is not null && migrate.ExitCode == 0 && !string.IsNullOrWhiteSpace(migrate.Stdout))
        {
            log("The last lines from migrate:");
            foreach (string line in migrate.Stdout.TrimEnd().Split('\n'))
                log("  " + Text.Line(line));
        }
        // setup, migrate og serveren avslutter med 5 når vilkårene ikke er godtatt (2026-12-07); da sies det, ikke bare at up feilet.
        if (await TermsRefusedByAsync(folder, ct) is { } refused)
            throw TermsRefused(folder, refused);
        throw new QueueyException("docker compose up did not start the installation.")
        {
            SuggestedAction = "See `queuey server status` and `queuey server logs`. The data is untouched.",
        };
    }

    /// <summary>
    /// Waits until every service that is meant to keep running is running and healthy; throws when one is not within
    /// <paramref name="timeout"/>, and says which and what state it is in.
    /// </summary>
    // Konsollet og Keycloak har ingen avhengige, så `up -d` venter ikke på at de blir friske. Det gjør dette.
    // En tjeneste som krasjer og startes på nytt, står som «restarting» og ikke «running». Før 2026-12-02 ventet dette bare
    // på tjenester som kjørte, så et konsoll i krasjløkke ble meldt som friskt (funnet på en ren Linux-runner).
    public static async Task WaitForHealthyAsync(ServerFolder folder, TimeSpan timeout, CancellationToken ct)
    {
        DateTimeOffset until = DateTimeOffset.UtcNow + timeout;
        while (true)
        {
            IReadOnlyList<ServiceState> services = await ServicesAsync(folder, ct);
            ServiceState? waiting = services.FirstOrDefault(s => !OneShot.Contains(s.Service) && !s.Healthy);
            if (waiting is null)
                return;
            // En server som nekter uten vilkårene, blir aldri frisk; det ventes ikke i fire minutter på den.
            if (services.FirstOrDefault(IsTermsRefusal) is { } refused)
                throw TermsRefused(folder, refused.Service);
            if (DateTimeOffset.UtcNow >= until)
                throw new QueueyException(
                    $"{waiting.Service} is {(waiting.Running && waiting.Health.Length > 0 ? waiting.Health : waiting.State)} after {timeout.TotalMinutes:0.#} minutes.")
                {
                    SuggestedAction = $"See `queuey server logs {waiting.Service}`.",
                };
            await Task.Delay(PollInterval, ct);
        }
    }

    // En tjeneste fra serverimaget som sist endte med 5; den kan stå som exited eller restarting.
    private static bool IsTermsRefusal(ServiceState service)
        => TermsGated.Contains(service.Service) && !service.Running && service.ExitCode == TermsRefusedExitCode;

    // Den første tjenesten som nektet uten vilkårene, eller null. Kan ikke ps svare, er det ingen å nevne.
    private static async Task<string?> TermsRefusedByAsync(ServerFolder folder, CancellationToken ct)
    {
        DockerResult ps = await ServerDocker.ComposeAsync(folder.Path, ct, "ps", "--all", "--format", "json");
        if (ps.ExitCode != 0)
            return null;
        try
        {
            return ParseServices(ps.Stdout).FirstOrDefault(IsTermsRefusal)?.Service;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The installation's services, from <c>docker compose ps --all --format json</c>.</summary>
    public static async Task<IReadOnlyList<ServiceState>> ServicesAsync(ServerFolder folder, CancellationToken ct)
    {
        DockerResult ps = await ServerDocker.ComposeAsync(folder.Path, ct, "ps", "--all", "--format", "json");
        if (ps.ExitCode != 0)
        {
            RequireTermsAccepted(folder, "Nothing was read.");
            throw new QueueyException($"docker compose ps failed: {ServerDocker.Detail(ps)}");
        }
        return ParseServices(ps.Stdout);
    }

    // Compose skriver ett objekt per linje (v2.21 og senere) eller én liste (eldre); begge leses.
    public static IReadOnlyList<ServiceState> ParseServices(string output)
    {
        string text = output.Trim();
        if (text.Length == 0)
            return Array.Empty<ServiceState>();
        IEnumerable<JsonElement> items = text.StartsWith('[')
            ? JsonDocument.Parse(text).RootElement.EnumerateArray().Select(e => e.Clone()).ToList()
            : text.Split('\n').Where(l => l.Trim().Length > 0).Select(l => JsonDocument.Parse(l).RootElement.Clone()).ToList();
        return items.Select(e => new ServiceState(
                LocalWorkspace.Str(e, "Service"), LocalWorkspace.Str(e, "State"), LocalWorkspace.Str(e, "Health"),
                e.TryGetProperty("ExitCode", out JsonElement code) && code.ValueKind == JsonValueKind.Number ? code.GetInt32() : 0))
            .OrderBy(s => s.Service, StringComparer.Ordinal)
            .ToList();
    }
}

/// <summary>What <see cref="Installation.GuardAsync"/> guards.</summary>
internal enum GuardFor
{
    /// <summary>Start or upgrade: the terms must be accepted.</summary>
    Starting,

    /// <summary>Stop: a running installation can always be stopped.</summary>
    Stopping,

    /// <summary>
    /// Stop and delete the data, with or without the terms accepted: Compose reads the folder with
    /// <see cref="Installation.DeletingDataEnvironment"/>.
    /// </summary>
    DeletingData,
}
