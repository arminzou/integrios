using System.Diagnostics;
using Integrios.Admin;
using Integrios.Ingestion;
using Integrios.Subscriber;
using Integrios.Worker;
using Microsoft.Extensions.Hosting.WindowsServices;

namespace Integrios;

public static class HostSelector
{
    public static readonly IReadOnlyDictionary<string, Func<string[], Task<int>>> Roles =
        new Dictionary<string, Func<string[], Task<int>>>(StringComparer.Ordinal)
        {
            [IngestionHost.Name] = IngestionHost.RunAsync,
            [AdminHost.Name] = AdminHost.RunAsync,
            [WorkerHost.Name] = WorkerHost.RunAsync,
            [SubscriberHost.Name] = SubscriberHost.RunAsync,
        };

    public static Task<int> RunAsync(string[] args, TextWriter error) => RunAsync(args, Roles, error);

    internal static Task<int> RunAsync(
        string[] args,
        IReadOnlyDictionary<string, Func<string[], Task<int>>> roles,
        TextWriter error)
    {
        if (args is [var name, .. var rest] && roles.TryGetValue(name, out var run))
            return RunRoleAsync(run, rest);

        error.WriteLine("Usage: integrios <role> [arguments]");
        error.WriteLine($"Roles: {string.Join(", ", roles.Keys)}");
        return Task.FromResult(2);
    }

    private static async Task<int> RunRoleAsync(Func<string[], Task<int>> run, string[] args)
    {
        try
        {
            return await run(args);
        }
        catch (Exception exception) when (OperatingSystem.IsWindows() && WindowsServiceHelpers.IsWindowsService())
        {
            // A role can fail before its host builds the Event Log logger, which would leave only a
            // generic .NET Runtime crash event; write it under the role's own source first.
            string source = run.Method.DeclaringType!.Assembly.GetName().Name!;
            try { EventLog.WriteEntry(source, $"{source} terminated: {exception}", EventLogEntryType.Error); }
            catch (Exception) { } // An unregistered source must not hide the original failure.
            throw;
        }
    }
}
