using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Plugins;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Bloom.Services;

/// <summary>
/// Whether Jellyfin installs new versions of Bloom on its own. Its <i>Update Plugins</i> task updates every plugin
/// whose manifest (meta.json in the plugin's folder) says <c>autoUpdate</c>, which is the default, and the dashboard
/// has no setting for it. Bloom sets that flag from its own setting instead.
/// <para>
/// A new version takes the flag from the meta.json in its zip, which says yes, so it is set again at each start: a
/// version the admin installs by hand keeps their choice.
/// </para>
/// </summary>
public sealed class AutoUpdate : IHostedService
{
    private readonly IPluginManager _plugins;
    private readonly FederationStore _store;
    private readonly ILogger<AutoUpdate> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="AutoUpdate"/> class.
    /// </summary>
    /// <param name="plugins">Jellyfin's plugin manager.</param>
    /// <param name="store">Store.</param>
    /// <param name="logger">Logger.</param>
    public AutoUpdate(IPluginManager plugins, FederationStore store, ILogger<AutoUpdate> logger)
    {
        _plugins = plugins;
        _store = store;
        _logger = logger;
    }

    /// <summary>
    /// Sets the flag of the running version: in memory, where the update task reads it, and in its meta.json, which
    /// Jellyfin reads when it starts.
    /// </summary>
    /// <param name="enabled">Whether Jellyfin updates Bloom on its own.</param>
    public void Apply(bool enabled)
    {
        var plugin = _plugins.GetPlugin(Plugin.PluginId);
        if (plugin is null)
        {
            _logger.LogWarning("Bloom: Jellyfin does not list Bloom among its plugins, automatic updates left as they are");
            return;
        }

        if (plugin.Manifest.AutoUpdate == enabled)
        {
            return;
        }

        plugin.Manifest.AutoUpdate = enabled;
        bool saved;
        try
        {
            saved = _plugins.SaveManifest(plugin.Manifest, plugin.Path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Bloom: could not write the manifest in {Path}", plugin.Path);
            saved = false;
        }

        if (saved)
        {
            _logger.LogInformation("Bloom: automatic updates {State}", enabled ? "on" : "off");
        }
        else
        {
            // Still applies until Jellyfin restarts, then again at the next start.
            _logger.LogWarning("Bloom: automatic updates {State} until Jellyfin restarts", enabled ? "on" : "off");
        }
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        Apply(_store.Snapshot().Settings.AutoUpdate);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
