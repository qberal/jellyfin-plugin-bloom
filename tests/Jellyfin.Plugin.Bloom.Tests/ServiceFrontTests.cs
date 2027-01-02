using Jellyfin.Plugin.Bloom.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Jellyfin.Plugin.Bloom.Tests;

public sealed class ServiceFrontTests
{
    private static readonly string Here = typeof(ServiceFrontTests).Assembly.GetName().Name!;

    public interface IGreeter
    {
        Task<string> GreetAsync(string name);

        int Count(int from);

        Task FailAsync();

        void Fail();
    }

    public sealed class Greeter : IGreeter, IDisposable
    {
        public bool Disposed { get; private set; }

        public Task<string> GreetAsync(string name) => Task.FromResult("Hello " + name);

        public int Count(int from) => from + 1;

        public Task FailAsync() => Task.FromException(new InvalidOperationException("later"));

        public void Fail() => throw new InvalidOperationException("now");

        public void Dispose() => Disposed = true;
    }

    public sealed class OtherGreeter : IGreeter
    {
        public Task<string> GreetAsync(string name) => Task.FromResult("Other " + name);

        public int Count(int from) => 0;

        public Task FailAsync() => Task.CompletedTask;

        public void Fail()
        {
        }
    }

    private static ServiceProvider Build(Action<IServiceCollection> jellyfin, BeforeCall<IGreeter> before, string? assembly = null)
    {
        var services = new ServiceCollection().AddLogging();
        jellyfin(services);
        ServiceFront<IGreeter>.Register(services, before, assembly ?? Here);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });
    }

    private static ServiceProvider Build(BeforeCall<IGreeter> before) => Build(s => s.AddSingleton<IGreeter, Greeter>(), before);

    [Fact]
    public async Task CallsGoToTheServiceOnceTheyArePrepared()
    {
        var ready = new TaskCompletionSource();
        using var services = Build((_, own, method, args) =>
        {
            Assert.IsType<Greeter>(own);
            if (method != nameof(IGreeter.GreetAsync))
            {
                return null;
            }

            args[0] = "Bob";
            return ready.Task;
        });
        var greeter = services.GetRequiredService<IGreeter>();

        var greeting = greeter.GreetAsync("Alice");
        Assert.False(greeting.IsCompleted);
        ready.SetResult();

        Assert.Equal("Hello Bob", await greeting);
        Assert.Equal(3, greeter.Count(2));
        Assert.Empty(services.GetServices<IHostedService>());
    }

    [Fact]
    public async Task ErrorsOfOursDoNotStopTheCallAndThoseOfTheServiceAreUnchanged()
    {
        using var services = Build((_, _, _, _) => throw new InvalidOperationException("ours"));
        var greeter = services.GetRequiredService<IGreeter>();

        Assert.Equal("Hello Alice", await greeter.GreetAsync("Alice"));
        Assert.Equal("now", Assert.Throws<InvalidOperationException>(greeter.Fail).Message);
        Assert.Equal("later", (await Assert.ThrowsAsync<InvalidOperationException>(greeter.FailAsync)).Message);
    }

    [Fact]
    public async Task PreparationThatFailsFailsTheCall()
    {
        using var services = Build((_, _, method, _) => method == nameof(IGreeter.GreetAsync) ? Task.FromException(new FileNotFoundException("no subtitle")) : null);

        await Assert.ThrowsAsync<FileNotFoundException>(() => services.GetRequiredService<IGreeter>().GreetAsync("Alice"));
    }

    [Fact]
    public void ServiceIsStillDisposedWithTheServer()
    {
        var services = Build((_, _, _, _) => null);
        services.GetRequiredService<IGreeter>();
        var own = services.GetRequiredService<Greeter>();

        services.Dispose();

        Assert.True(own.Disposed);
    }

    // Another plugin may have replaced the service, in any of these ways, and Jellyfin may change too.
    public static TheoryData<string, Action<IServiceCollection>> OtherRegistrations => new()
    {
        { "factory", s => s.AddSingleton<IGreeter>(_ => new OtherGreeter()) },
        { "instance", s => s.AddSingleton<IGreeter>(new OtherGreeter()) },
        { "added", s => s.AddSingleton<IGreeter, Greeter>().AddSingleton<IGreeter, OtherGreeter>() },
        { "scoped", s => s.AddScoped<IGreeter, OtherGreeter>() },
        { "keyed", s => s.AddKeyedSingleton<IGreeter, Greeter>("key").AddSingleton<IGreeter>(_ => new OtherGreeter()) }
    };

    [Theory]
    [MemberData(nameof(OtherRegistrations))]
    public async Task ServiceRegisteredAnotherWayIsLeftAlone(string way, Action<IServiceCollection> register)
    {
        using var services = Build(register, (_, _, _, _) => throw new InvalidOperationException(way));
        using var scope = services.CreateScope();

        Assert.Equal("Other Alice", await scope.ServiceProvider.GetRequiredService<IGreeter>().GreetAsync("Alice"));
        await Assert.Single(services.GetServices<IHostedService>()).StartAsync(CancellationToken.None);
    }

    [Fact]
    public void ServiceOfAnotherPluginIsLeftAlone()
    {
        using var services = Build(s => s.Replace(ServiceDescriptor.Singleton<IGreeter, OtherGreeter>()), (_, _, _, _) => null, "MediaBrowser.MediaEncoding");

        Assert.IsType<OtherGreeter>(services.GetRequiredService<IGreeter>());
    }

    [Fact]
    public void MissingServiceDoesNotStopThePlugin()
    {
        using var services = Build(_ => { }, (_, _, _, _) => null);

        Assert.Null(services.GetService<IGreeter>());
    }
}
