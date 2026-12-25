using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wondarr.Core.Domain;
using Wondarr.Core.Logging;
using Wondarr.Core.Notifications;
using Wondarr.Core.Persistence;

namespace Wondarr.Core.ImportLists;

/// <summary>
/// At startup, hands the secrets of every stored import list (a list's own API key) to the log
/// redactor, so they are redacted from the first log line after a restart. Registered after the
/// migration service, so the table is there.
/// </summary>
public sealed class ImportListSecretRegistrar : IHostedService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly ISecretRegistry _secrets;

    /// <summary>Initialises a new instance of the <see cref="ImportListSecretRegistrar"/> class.</summary>
    /// <param name="scopes">Creates the scope the database and the providers are read in.</param>
    /// <param name="secrets">The redactor's secret registry.</param>
    public ImportListSecretRegistrar(IServiceScopeFactory scopes, ISecretRegistry secrets)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        ArgumentNullException.ThrowIfNull(secrets);

        _scopes = scopes;
        _secrets = secrets;
    }

    /// <summary>Registers every secret field of one list's settings.</summary>
    /// <param name="secrets">The redactor's secret registry.</param>
    /// <param name="settings">The settings, as stored or as sent.</param>
    /// <param name="fields">The provider's fields, which say what is secret.</param>
    internal static void Register(ISecretRegistry secrets, JsonElement settings, IReadOnlyList<NotificationField> fields)
    {
        NotificationSecrets.Register(secrets, settings, fields);

        if (settings.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        // A provider trims what it reads, so the trimmed value is what a request URL carries.
        foreach (var field in fields.Where(field => field.Secret))
        {
            if (settings.TryGetProperty(field.Name, out var value)
                && value.ValueKind == JsonValueKind.String
                && value.GetString()?.Trim() is { } trimmed
                && trimmed != NotificationSecrets.Mask)
            {
                secrets.Register(trimmed);
            }
        }
    }

    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<WondarrDbContext>();

        List<ImportList> lists;

        try
        {
            lists = await database.ImportLists
                .AsNoTracking()
                .Where(list => list.Type != ImportList.PasteType)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            // No table yet (a host that did not migrate): the secrets are registered as they are saved.
            return;
        }

        if (lists.Count == 0)
        {
            return;
        }

        var providers = scope.ServiceProvider.GetServices<IImportListProvider>().ToList();

        foreach (var list in lists)
        {
            var provider = providers.FirstOrDefault(candidate =>
                string.Equals(candidate.Type, list.Type, StringComparison.OrdinalIgnoreCase));

            if (provider is not null)
            {
                Register(_secrets, NotificationSecrets.Read(list.Settings), provider.Fields);
            }
        }
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
