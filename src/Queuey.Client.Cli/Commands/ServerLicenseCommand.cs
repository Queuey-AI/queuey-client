using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Queuey.Server.Hosting;

namespace Queuey.Client.Cli;

/// <summary>
/// <c>queuey server license</c>: shows what the installation's license entitles it to, with the volume counted now.
/// <c>queuey server license install &lt;file&gt;</c>: installs a license file from the Queuey console in the installation, after
/// the running server has judged it. The CLI holds no license keys and never checks a signature itself; a file the server
/// does not accept for this installation is not installed, and the license the installation has stays as it was.
/// </summary>
// Selfhost steg 1.8 (2026-12-01). Før dette la kunden filen inn for hånd, som license/README.md i pakken beskriver, og fikk
// først vite at den var feil når status viste Free.
internal static class ServerLicenseCommand
{
    /// <summary>The options of <c>server license</c>: the verb and the file are its two arguments, and both can be left out.</summary>
    public static readonly CommandOptions Options = new("server license", flags: new[] { "json" }, values: new[] { "dir" }, positionals: 2);

    private const string ConsoleTab = "the Self-hosted tab in the Queuey console";

    // Filen kommer to steder fra (2026-12-04): lenken ved aktiveringskoden i installasjonens eget konsoll (/activate i Queueys
    // konsoll), og Self-hosted-fanen. Fornyelse skjer bare i fanen, så ConsoleTab står alene der det gjelder fornyelse.
    private const string LicenseSource = "through the activation link in this installation's console, or from " + ConsoleTab;

    /// <summary>
    /// What <c>server license</c> says after the volume it shows, in the server's own words: the server's <c>license</c>
    /// command writes the same line. <c>scripts/check-queuey-vectors.sh</c> fails when the two differ.
    /// </summary>
    // Kommandoen i containeren teller volumet selv, nå. Den kjørende serveren fryser og tiner ved sin egen telling én gang i
    // døgnet, så de to kan være uenige til da (2026-12-07: `status` viste «License: Free.» for en installasjon som fortsatt
    // var fryst). Samme vilkår som serveren: bare når et volum er telt og en grense gjelder. Ordlyden er produkteiers
    // (2026-12-07).
    internal const string CountedJustNow =
        "  Usage was counted just now. The running server may still be frozen until its next daily count.";

    /// <summary>What <c>server license install</c> was given: the file as typed, and the license in it.</summary>
    internal sealed record Request(string File, string License);

    /// <summary>
    /// The verb and the file, read and checked before anything else runs: a wrong verb or a file that is not a license is a
    /// usage error, and nothing is changed. Throws <see cref="CliUsageException"/>. The file's content is never in an error.
    /// Null without a verb: the command shows the license.
    /// </summary>
    public static Request? Parse(ArgMap map)
    {
        string verb = map.Positionals.Count > 0 ? map.Positionals[0] : "";
        switch (verb)
        {
            case "":
                return null;
            case "renew":
                throw new CliUsageException("renew_in_console",
                    $"A license is renewed on {ConsoleTab}, not with queuey.",
                    "Download the new license file there, and install it with `queuey server license install <file>`.");
            case "install":
                break;
            default:
                throw new CliUsageException("unknown_subcommand",
                    $"Unknown license subcommand '{CliErrors.Shown(verb)}'. Expected: install, or none to show the license.",
                    "Install a license file with `queuey server license install <file>`.");
        }

        if (map.Positionals.Count < 2 || string.IsNullOrWhiteSpace(map.Positionals[1]))
            throw new CliUsageException("missing_argument", "Missing the license file: queuey server license install <file>.",
                $"Download the installation's license {LicenseSource}, and give the path to that file.");
        string file = map.Positionals[1];
        return new Request(file, Read(file));
    }

    // Filen er kundens, på denne maskinen. Den leses bare for å se at den er formet som en lisens; signaturen er serverens.
    private static string Read(string file)
    {
        string full = Path.GetFullPath(file);
        if (!File.Exists(full))
        {
            // Stien vises som apply og publish viser sin. Men er argumentet lisensen selv, limt inn i stedet for en sti, vises
            // ingenting av det: lisensens innhold står aldri i utdata.
            if (LicenseFile.AsCompactJws(file) is not null)
                throw new CliUsageException("missing_file",
                    "The argument is a license itself, not the path to a license file. It is not shown.",
                    "Save the license in a file, and give the path to that file.");
            throw new CliUsageException("missing_file", $"There is no license file at '{full}'.",
                $"Give the path to the license file you downloaded {LicenseSource}.");
        }

        long length = new FileInfo(full).Length;
        if (length > LicenseFile.MaxBytes)
            throw new CliUsageException("file_too_large",
                string.Create(CultureInfo.InvariantCulture, $"{full} is {length:N0} bytes, and a license file is at most 64 KB. It is not a license file."),
                $"Download the installation's license {LicenseSource}, and install that file.");

        string text = CliFiles.ReadAllText(full);
        if (text.Trim().Length == 0)
            throw new CliUsageException("file_empty", $"{full} is empty.",
                $"Download the installation's license {LicenseSource}, and install that file.");

        return LicenseFile.AsCompactJws(text)
               ?? throw new CliUsageException("not_a_license",
                   $"{full} is not a license file. A license file is the signed license Queuey issues for an installation: " +
                   "one line of three base64url parts separated by dots.",
                   $"Download the installation's license {LicenseSource}, and install that file.");
    }

    /// <summary>
    /// Shows what the license of the installation in <paramref name="folder"/> entitles it to, counted when the command
    /// runs: the lines <c>server status</c> shows, with the first one as <c>License entitlement: …</c> and without the
    /// freeze, and <see cref="CountedJustNow"/> after the volume when it was counted against a limit. Exit 0 when the
    /// license was read.
    /// </summary>
    // 2026-12-07: «Test delivery skipped»-linjene for en fryst installasjon viser hit. Status leser lisensen bare fra en server
    // som kjører, og her også; men her er en lisens som ikke kan leses, en feil, for den er alt kommandoen skal vise.
    public static async Task<int> ShowAsync(ServerFolder folder, bool json, CancellationToken ct)
    {
        folder.RequirePackage();
        LicenseAnswer answer = (await Installation.ServicesAsync(folder, ct)).Any(s => s.Service == "server" && s.Running)
            ? await ServerLicense.ReadAsync(folder, ct)
            : LicenseAnswer.Missing("not read, because the server is not running.");

        if (answer.License is null)
        {
            string message = $"The installation's license was {answer.Unavailable}";
            return answer.Problem switch
            {
                LicenseAnswerProblem.NotAsked => Fail(json, "server_not_running", message, "Start it with `queuey server start`."),
                LicenseAnswerProblem.OlderServer => Fail(json, "license_unavailable", message,
                    "A newer server version has it: `queuey server upgrade --version <v>`."),
                _ => Fail(json, "license_unavailable", message, "See `queuey server logs server`, and try again."),
            };
        }

        if (json)
        {
            Console.WriteLine(JsonSerializer.Serialize(new { license = answer.Json }, CliHost.JsonOut));
            return ExitCodes.Success;
        }

        foreach (string line in ServerCommand.LicenseLines(answer, entitlementOnly: true))
            Console.WriteLine(line);
        return ExitCodes.Success;
    }

    /// <summary>Installs the license in <paramref name="request"/> in the installation in <paramref name="folder"/>.</summary>
    public static async Task<int> InstallAsync(ServerFolder folder, Request request, bool json, CancellationToken ct)
    {
        folder.RequirePackage();
        bool hadLicense = File.Exists(LicenseFile.PathIn(folder));
        LicenseInstallResult result = await LicenseFile.InstallAsync(folder, request.License, ct);
        LicenseAnswer answer = result.Answer;

        switch (result.Outcome)
        {
            case LicenseInstallOutcome.ServerNotRunning:
                return Fail(json, "server_not_running",
                    $"The server checks a license before it is installed, and the server of the installation in {folder.Path} is not running. Nothing was installed.",
                    "Start it with `queuey server start`, then install the license again.");

            case LicenseInstallOutcome.NotChecked:
                string byHand = $"Nothing was changed. The file can be put in by hand, as {LicenseFile.Folder}/README.md in {folder.Path} describes; " +
                                "`queuey server status` then shows what the server makes of it.";
                return answer.Problem switch
                {
                    LicenseAnswerProblem.OlderServer => Fail(json, "license_check_unavailable",
                        "This server version cannot check a license file (it has no license command), so nothing was installed.", byHand),
                    LicenseAnswerProblem.NotALicense => Fail(json, "license_check_unreadable",
                        "The server's answer to the license check could not be read, so nothing was installed.", byHand),
                    LicenseAnswerProblem.AnotherLicense => Fail(json, "license_check_other_license",
                        "The server answered about the license it has, not about the offered file, so nothing was installed.",
                        $"Nothing was changed. The server reads its license from somewhere else than {LicenseFile.FolderInContainer} " +
                        "(License:Path in its configuration). Put the file where it reads it; `queuey server status` then shows what the server makes of it."),
                    LicenseAnswerProblem.TimedOut => Fail(json, "license_check_timeout",
                        string.Create(CultureInfo.InvariantCulture,
                            $"The server did not answer the license check within {ServerLicense.Timeout.TotalSeconds:0.#} seconds, so nothing was installed."),
                        "Nothing was changed. See `queuey server status` and `queuey server logs server`, and try again."),
                    _ => Fail(json, "license_check_failed",
                        $"The server could not check the license, so nothing was installed: the license was {answer.Unavailable}",
                        "Nothing was changed. See `queuey server logs server`, and try again."),
                };

            case LicenseInstallOutcome.Refused:
                // Filens egen grunn når serveren har den (fra 1.0.1): en avvist fil forklares av fila alene. reason begynner med
                // volumsetningen når installasjonen er over Free, og leses da som at den er frosset nå (selfhost-funn 5, 2026-12-14).
                string? serverReason = answer.License?.FileReason is { Length: > 0 } ofFile ? ofFile : answer.License?.Reason;
                string reason = serverReason is { Length: > 0 } said ? said : "It is not a license for this installation.";
                // «No license file.» betyr at serveren ikke så kandidaten: mappen er ikke montert der pakken monterer den.
                string action = reason.EndsWith("No license file.", StringComparison.Ordinal)
                    ? $"The server did not see the file in {LicenseFile.FolderInContainer}. Check that compose.yaml mounts ./{LicenseFile.Folder} there, as the package's does."
                    : $"Download this installation's license again from {ConsoleTab}, and renew it there if it has expired. " +
                      "The installation's activation code is in `queuey server status`.";
                return Fail(json, "license_refused",
                    $"The server does not accept the license: {reason} " +
                    (hadLicense ? "The current license is untouched." : "Nothing was installed."),
                    action, new Dictionary<string, object?> { ["reason"] = serverReason, ["license"] = answer.Json });
        }

        if (json)
        {
            Console.WriteLine(JsonSerializer.Serialize(new { installed = true, path = result.Path, license = answer.Json }, CliHost.JsonOut));
            return ExitCodes.Success;
        }

        InstallationLicense license = answer.License!;
        Console.WriteLine($"Installed the license in {result.Path}.");
        foreach (string line in ServerCommand.LicenseLines(answer))
            Console.WriteLine(line);
        // En lisens serveren godtar, kan likevel la installasjonen stå frosset eller i fristen etter utløp; det skal ikke gå forbi.
        if (license.State == "frozen")
            Console.WriteLine("The license is installed, but the installation is frozen: it received more events than the license covers (see above).");
        else if (license.State == "grace")
            Console.WriteLine("The license is installed, but it has expired" +
                                     (license.GraceEndsAt is { } ends ? string.Create(CultureInfo.InvariantCulture, $"; it counts until {ends:yyyy-MM-dd}") : "") +
                                     $". Renew it on {ConsoleTab}.");
        Console.WriteLine("The server takes it into use within about a minute, without a restart, " +
                                 "and the console's license page shows it from then.");
        return ExitCodes.Success;
    }

    private static int Fail(bool json, string code, string message, string action, IReadOnlyDictionary<string, object?>? details = null)
        => CliErrors.Write(json, code, message, action, status: null, ExitCodes.RuntimeError, "Error", details);
}
