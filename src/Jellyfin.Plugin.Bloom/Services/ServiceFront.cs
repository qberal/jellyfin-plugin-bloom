using System;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Bloom.Services;

/// <summary>
/// Looks at a call to one of Jellyfin's services before it is made.
/// </summary>
/// <typeparam name="T">The service.</typeparam>
/// <param name="services">Service provider.</param>
/// <param name="own">Jellyfin's own service.</param>
/// <param name="method">Name of the method.</param>
/// <param name="args">Its arguments, which may be replaced.</param>
/// <returns>What to wait for before the call is made, or null.</returns>
public delegate Task? BeforeCall<T>(IServiceProvider services, T own, string method, object?[] args);

/// <summary>
/// Stands in front of one of Jellyfin's services, to prepare some of the calls. Every call is then made to Jellyfin's
/// own service, including those of methods added by a later version of Jellyfin.
/// </summary>
/// <typeparam name="T">The service.</typeparam>
public class ServiceFront<T> : DispatchProxy
    where T : class
{
    private IServiceProvider _services = null!;
    private T _own = null!;
    private BeforeCall<T> _before = null!;
    private ILogger _logger = null!;

    /// <summary>
    /// Puts Bloom in front of a service. When it is not registered the way Jellyfin does it (another plugin replaced it),
    /// or when anything else goes wrong, it is left as it is.
    /// </summary>
    /// <param name="services">Jellyfin's services.</param>
    /// <param name="before">Called before each call. If it throws, the call is made as if Bloom was not there. What it
    /// returns may fail, and the call with it.</param>
    /// <param name="assembly">Where Jellyfin's own service is.</param>
    public static void Register(IServiceCollection services, BeforeCall<T> before, string assembly = "MediaBrowser.MediaEncoding")
    {
        var found = services.Where(d => d.ServiceType == typeof(T)).ToList();
        if (found is not [{ IsKeyedService: false } jellyfin]
            || jellyfin is not { Lifetime: ServiceLifetime.Singleton, ImplementationType: { } type }
            || type.Assembly.GetName().Name != assembly)
        {
            services.AddSingleton<IHostedService>(sp => new Note(Logger(sp)));
            return;
        }

        services.AddSingleton(type);
        services[services.IndexOf(jellyfin)] = ServiceDescriptor.Singleton(sp =>
        {
            var own = (T)sp.GetRequiredService(type);
            try
            {
                var front = Create<T, ServiceFront<T>>();
                var self = (ServiceFront<T>)(object)front;
                (self._services, self._own, self._before, self._logger) = (sp, own, before, Logger(sp));
                return front;
            }
            catch (Exception ex)
            {
                Logger(sp).LogWarning(ex, "Bloom: {Service} is used as it is, without what Bloom adds for friends' files", typeof(T).Name);
                return own;
            }
        });
    }

    /// <inheritdoc />
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        Task? before = null;
        try
        {
            before = _before(_services, _own, targetMethod!.Name, args!);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Bloom: {Method} goes on without what Bloom adds for friends' files", targetMethod!.Name);
        }

        var returns = targetMethod!.ReturnType;
        return before is null || !returns.IsGenericType || returns.GetGenericTypeDefinition() != typeof(Task<>)
            ? Call(targetMethod, args)
            : typeof(ServiceFront<T>).GetMethod(nameof(CallAfterAsync), BindingFlags.NonPublic | BindingFlags.Instance)!
                .MakeGenericMethod(returns.GenericTypeArguments[0])
                .Invoke(this, [before, targetMethod, args]);
    }

    private static ILogger Logger(IServiceProvider services) => services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(Plugin).Namespace + ".Services.ServiceFront");

    private object? Call(MethodInfo method, object?[]? args) => method.Invoke(_own, BindingFlags.DoNotWrapExceptions, null, args, null);

    private async Task<TResult> CallAfterAsync<TResult>(Task before, MethodInfo method, object?[]? args)
    {
        await before.ConfigureAwait(false);
        return await ((Task<TResult>)Call(method, args)!).ConfigureAwait(false);
    }

    /// <summary>Says at startup that the service was left alone: nothing can be logged while services are registered.</summary>
    private sealed class Note(ILogger logger) : BackgroundService
    {
        protected override Task ExecuteAsync(System.Threading.CancellationToken stoppingToken)
        {
            logger.LogWarning("Bloom: {Service} was replaced by another plugin. Subtitles and fonts inside friends' files work, without what Bloom does to get them faster", typeof(T).Name);
            return Task.CompletedTask;
        }
    }
}
