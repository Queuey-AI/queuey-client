using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Queuey.Server.Hosting;

namespace Queuey.Client.Cli;

/// <summary>
/// <c>queuey server key</c>: gives the installation's key, the one <c>queuey server start</c> made for the developer's
/// workspace, to the person, by the same rule as <c>queuey keys mint</c>: <c>--write &lt;file&gt;</c> puts it where an app
/// reads it, <c>--show-secret</c> prints it, and without either no secret is printed.
/// </summary>
// 2026-12-05: nøkkelen lå i app-key.json, og bare biblioteket ga den videre. CLI-en viser den nå
// etter husregelen for hemmeligheter, så en person kan gi den til en app eller en MCP-klient uten å åpne fila.
internal static class ServerKeyCommand
{
    public static readonly CommandOptions Options = new("server key", flags: new[] { "json", "show-secret" }, values: new[] { "dir", "write" });

    public static int Run(ServerFolder folder, ArgMap map)
    {
        bool json = map.Has("json");
        if (map.Has("write") && string.IsNullOrWhiteSpace(map.Get("write")))
            return CliErrors.Usage(map, "missing_value", "--write takes where the key goes: .env (or another file), or user-secrets.");

        folder.RequirePackage();
        // Målet sjekkes før noe skrives, som for keys mint. Her lages ingen nøkkel, så feilen sier at ingenting ble skrevet.
        SecretTarget? target = map.Get("write") is { } write ? SecretTarget.Parse(write, "Nothing was written.", "the installation's key") : null;

        if (AppKeyRecord.Read(folder) is not { } key)
            return CliErrors.Configuration(map, "no_key", $"The installation in {folder.Path} has no key yet.",
                "`queuey server start` makes it, unless the installation is frozen; `queuey server status` says whether it is.");

        LocalPorts ports = folder.Ports;
        var values = new (string Name, string Value)[]
        {
            (QueueyEnvironmentVariables.ApiBase, ports.ApiUrl),
            (QueueyEnvironmentVariables.IngressBase, ports.IngressUrl),
            (QueueyEnvironmentVariables.ApiKey, key.ApiKey),
            (QueueyEnvironmentVariables.Tenant, key.Tenant),
            (QueueyEnvironmentVariables.License, key.License),
        };
        string[] names = values.Select(v => v.Name).ToArray();
        string file = folder.File(ServerFolder.AppKeyFile);

        if (target is null && !map.Has("show-secret"))
            return Guide(json, file, key, ports, names);

        if (target is not null)
            return Written(map, target, key, values);

        // --show-secret: den eneste veien til nøkkelen i terminalen, valgt med vilje.
        Console.Error.WriteLine("Warning: --show-secret prints the key. Anything that reads this terminal or its log has it now.");
        if (json)
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                apiKey = key.ApiKey,
                tenant = key.Tenant,
                license = key.License,
                apiBase = ports.ApiUrl,
                ingressBase = ports.IngressUrl,
                variables = names,
            }, CliHost.JsonOut));
            return ExitCodes.Success;
        }

        Console.WriteLine($"The installation's key, for workspace {key.Tenant}:");
        Console.WriteLine();
        foreach (var (name, value) in values)
            Console.WriteLine($"  {name} = {TerminalText.Line(value)}");
        return ExitCodes.Success;
    }

    private static int Guide(bool json, string file, AppKeyRecord key, LocalPorts ports, string[] names)
    {
        if (json)
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                shown = false,
                file,
                tenant = key.Tenant,
                license = key.License,
                apiBase = ports.ApiUrl,
                ingressBase = ports.IngressUrl,
                variables = names,
                write = new[] { ".env", SecretTarget.UserSecretsWord },
            }, CliHost.JsonOut));
            return ExitCodes.Success;
        }

        Console.WriteLine($"The installation's key, for workspace {key.Tenant}, is in {file}; it is not shown. {AppKey.WhatItMay}");
        Console.WriteLine("  To put it where an app reads it, without showing it: queuey server key --write .env");
        Console.WriteLine("  --write takes .env (or another file git ignores) or user-secrets (the .NET project's user secrets).");
        Console.WriteLine("  --show-secret prints it here instead.");
        return ExitCodes.Success;
    }

    private static int Written(ArgMap map, SecretTarget target, AppKeyRecord key, IReadOnlyList<(string Name, string Value)> values)
    {
        bool json = map.Has("json");
        if (!values.All(v => EnvFile.IsSafeValue(v.Value)))
            return CliErrors.Write(json, "key_unwritable",
                $"The key or an address has characters {target.Shown} cannot hold safely, so nothing was written. The key is not shown.",
                null, status: null, ExitCodes.RuntimeError, "Error");

        string? tightenedFrom;
        IReadOnlyDictionary<string, string?> previous;
        try
        {
            (previous, tightenedFrom) = target.Write(values);
        }
        catch (CliFileException ex)
        {
            return CliErrors.Write(json, ex.Code, $"Could not write the key to {target.Shown}: {ex.Message} The key is not shown.",
                "Fix where it goes, and run the command again.", status: null, ExitCodes.Configuration, "Error");
        }

        string[] names = values.Select(v => v.Name).ToArray();
        // Som keys mint: en annen API-nøkkel som sto der, virker til den trekkes tilbake. Den vises maskert.
        string? replacedApiKey = previous.TryGetValue(QueueyEnvironmentVariables.ApiKey, out string? old) && old is not null && old != key.ApiKey
            ? CliHost.MaskKey(old)
            : null;
        if (json)
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                tenant = key.Tenant,
                license = key.License,
                file = target.Kind == "file" ? map.Get("write") : null,
                target = target.Kind,
                written = target.Shown,
                variables = names,
                mode = target.Kind == "file" ? "0600" : null,
                tightenedFrom,
                replacedApiKey,
            }, CliHost.JsonOut));
        }
        else
        {
            Console.WriteLine($"Wrote {string.Join(", ", names)} to {target.Shown}. The key is not shown.");
            Console.WriteLine(target.Kind != "file"
                ? "The app reads them from its configuration, with QueueyOptions.UseSettings(key => configuration[key])."
                : "The SDK reads them from the environment, not from a file: load the file into the app's environment, or write to " +
                  "user-secrets instead.");
        }
        if (replacedApiKey is not null)
            Console.Error.WriteLine($"Note: {target.Shown} held another QUEUEY_API_KEY ({TerminalText.Line(replacedApiKey)}) before. It may still " +
                                    "work, and it may reach the whole license, not one workspace: revoke it in the Queuey console if nothing needs it.");
        if (tightenedFrom is not null)
            Console.Error.WriteLine($"Note: {target.Shown} had mode {tightenedFrom}; it is 0600 now, readable and writable only by you.");
        return ExitCodes.Success;
    }
}
