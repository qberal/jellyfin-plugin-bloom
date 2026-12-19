using System.Reflection;
using Jellyfin.Plugin.Bloom.Api;
using Jellyfin.Plugin.Bloom.Models;
using Jellyfin.Plugin.Bloom.Services;
using MediaBrowser.Common.Plugins;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Bloom.Tests;

public sealed class AutoUpdateTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bloom-autoupdate-" + Guid.NewGuid().ToString("N"));
    private readonly FederationPaths _paths;
    private readonly FederationStore _store;
    private readonly PluginsStub _stub;
    private readonly AutoUpdate _autoUpdate;

    public AutoUpdateTests()
    {
        _paths = new FederationPaths(_root);
        _store = new FederationStore(_paths, null, NullLogger<FederationStore>.Instance);
        var plugins = DispatchProxy.Create<IPluginManager, PluginsStub>();
        _stub = (PluginsStub)plugins;

        // As Jellyfin installs it from the catalog: the meta.json in the zip says yes.
        _stub.Bloom = new LocalPlugin(Path.Combine(_root, "plugins", "Bloom_0.4.9.0"), true, new PluginManifest { Id = Plugin.PluginId, Name = "Bloom", AutoUpdate = true });
        _autoUpdate = new AutoUpdate(plugins, _store, NullLogger<AutoUpdate>.Instance);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    [Fact]
    public async Task JellyfinUpdatesBloomByDefault()
    {
        await _autoUpdate.StartAsync(CancellationToken.None);

        Assert.True(_stub.Bloom!.Manifest.AutoUpdate);
        Assert.Empty(_stub.Saved);
    }

    [Fact]
    public void TurningItOffTellsJellyfinAndSavesTheManifest()
    {
        _autoUpdate.Apply(false);

        Assert.False(_stub.Bloom!.Manifest.AutoUpdate);
        Assert.Equal(_stub.Bloom.Path, Assert.Single(_stub.Saved));

        _autoUpdate.Apply(true);

        Assert.True(_stub.Bloom.Manifest.AutoUpdate);
        Assert.Equal(2, _stub.Saved.Count);
    }

    [Fact]
    public async Task AVersionInstalledByHandKeepsTheChoice()
    {
        _store.Update(s => s.Settings.AutoUpdate = false);

        await _autoUpdate.StartAsync(CancellationToken.None);

        Assert.False(_stub.Bloom!.Manifest.AutoUpdate);
        Assert.Single(_stub.Saved);
    }

    [Fact]
    public void AManifestThatCannotBeWrittenStillAppliesUntilRestart()
    {
        _stub.SaveFails = true;

        _autoUpdate.Apply(false);

        Assert.False(_stub.Bloom!.Manifest.AutoUpdate);
    }

    [Fact]
    public void NothingHappensWhenJellyfinDoesNotListBloom()
    {
        _stub.Bloom = null;

        _autoUpdate.Apply(false);

        Assert.Empty(_stub.Saved);
    }

    [Fact]
    public async Task SavingTheSettingsAppliesIt()
    {
        var admin = new AdminController(_store, null!, null!, null!, null!, null!, null!, null!, _paths, null!, null!, null!, _autoUpdate, null!, null!, null!, NullLogger<AdminController>.Instance);

        await admin.SaveSettings(new FederationSettings { AutoUpdate = false });

        Assert.False(_store.Snapshot().Settings.AutoUpdate);
        Assert.False(_stub.Bloom!.Manifest.AutoUpdate);
    }

    public class PluginsStub : DispatchProxy
    {
        public LocalPlugin? Bloom { get; set; }

        public bool SaveFails { get; set; }

        public List<string> Saved { get; } = [];

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod?.Name)
            {
                case nameof(IPluginManager.GetPlugin):
                    return Bloom is not null && Bloom.Id == (Guid)args![0]! ? Bloom : null;
                case nameof(IPluginManager.SaveManifest):
                    if (SaveFails)
                    {
                        throw new UnauthorizedAccessException();
                    }

                    Saved.Add((string)args![1]!);
                    return true;
                default:
                    throw new NotSupportedException(targetMethod?.Name);
            }
        }
    }
}
