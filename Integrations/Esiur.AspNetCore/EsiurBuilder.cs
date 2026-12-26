using Esiur.Protocol;
using Esiur.Resource;
using Esiur.Security.Authority;
using Esiur.Security.Authority.Providers;
using Esiur.Security.Cryptography;
using Esiur.Stores;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Esiur.AspNetCore;

/// <summary>
/// Fluent registration surface for an Esiur runtime hosted by ASP.NET Core.
/// </summary>
public sealed class EsiurBuilder
{
    internal EsiurBuilder(IServiceCollection services) => Services = services;

    /// <summary>The application service collection.</summary>
    public IServiceCollection Services { get; }

    /// <summary>Uses an existing Warehouse. The ASP.NET host owns its lifecycle by default.</summary>
    public EsiurBuilder UseWarehouse(Warehouse warehouse, bool manageLifecycle = true)
    {
        ArgumentNullException.ThrowIfNull(warehouse);
        Services.Configure<EsiurOptions>(options =>
        {
            options.Warehouse = warehouse;
            options.ManageWarehouseLifecycle = manageLifecycle;
        });
        return this;
    }

    /// <summary>
    /// Uses an existing EP server. <paramref name="serverPath"/> is used only when the
    /// server is not already attached to the Warehouse.
    /// </summary>
    public EsiurBuilder UseServer(EpServer server, string serverPath = "sys/server")
    {
        ArgumentNullException.ThrowIfNull(server);
        var path = EsiurConfigurationPath.Normalize(serverPath);
        Services.Configure<EsiurOptions>(options =>
        {
            options.Server = server;
            options.ServerPath = path;
        });
        return this;
    }

    /// <summary>Configures the final EP server, including externally supplied servers.</summary>
    public EsiurBuilder ConfigureServer(Action<EpServer> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        Services.Configure<EsiurOptions>(options => options.ServerConfigurations.Add(configure));
        return this;
    }

    /// <summary>
    /// Explicitly allows unauthenticated EP sessions. Use this only for resources whose
    /// authorization policy is safe for anonymous callers.
    /// </summary>
    public EsiurBuilder AllowAnonymous()
    {
        Services.Configure<EsiurOptions>(options =>
            options.ServerConfigurations.Add(server =>
                server.AllowUnauthorizedAccess = true));
        return this;
    }

    /// <summary>Rejects EP sessions that do not negotiate authenticated encryption.</summary>
    public EsiurBuilder RequireEncryption()
    {
        Services.Configure<EsiurOptions>(options =>
            options.ServerConfigurations.Add(server => server.RequireEncryption = true));
        return this;
    }

    /// <summary>
    /// Includes remote exception messages in addition to stable error codes. Prefer the
    /// code-only default in production because messages can contain application details.
    /// </summary>
    public EsiurBuilder IncludeExceptionMessages()
    {
        Services.Configure<EsiurOptions>(options =>
            options.ServerConfigurations.Add(server =>
                server.ExceptionLevel |= Esiur.Core.ExceptionLevel.Code
                    | Esiur.Core.ExceptionLevel.Message));
        return this;
    }

    /// <summary>
    /// Sends the text <paramref name="message"/> answers for an error, and nothing when it answers
    /// null, while other messages stay out (see <see cref="EpServer.PublicErrorMessage"/>). For
    /// refusals a client words by their text; answer only texts known in advance.
    /// </summary>
    public EsiurBuilder PublicErrorMessages(Func<Exception, string?> message)
    {
        ArgumentNullException.ThrowIfNull(message);
        Services.Configure<EsiurOptions>(options =>
            options.ServerConfigurations.Add(server => server.PublicErrorMessage = message!));
        return this;
    }

    /// <summary>
    /// Sets whether Esiur's own log is forwarded to the host's <c>ILogger</c> (on by default;
    /// see <see cref="EsiurOptions.ForwardSystemLog"/>).
    /// </summary>
    public EsiurBuilder ForwardSystemLog(bool forward = true)
    {
        Services.Configure<EsiurOptions>(options => options.ForwardSystemLog = forward);
        return this;
    }

    /// <summary>Limits copied outbound WebSocket data retained per connection.</summary>
    public EsiurBuilder LimitPendingWebSocketSendBytes(long maximumBytes)
    {
        if (maximumBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maximumBytes));

        Services.Configure<EsiurOptions>(options =>
            options.MaximumPendingWebSocketSendBytes = maximumBytes);
        return this;
    }

    /// <summary>Limits copied outbound WebSocket data retained by the whole Esiur host.</summary>
    public EsiurBuilder LimitTotalPendingWebSocketSendBytes(long maximumBytes)
    {
        if (maximumBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maximumBytes));

        Services.Configure<EsiurOptions>(options =>
            options.MaximumTotalPendingWebSocketSendBytes = maximumBytes);
        return this;
    }

    /// <summary>Configures the final Warehouse runtime limits.</summary>
    public EsiurBuilder ConfigureWarehouse(Action<WarehouseConfiguration> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        Services.Configure<EsiurOptions>(options => options.WarehouseConfigurations.Add(configure));
        return this;
    }

    /// <summary>Adds an in-memory root store.</summary>
    public EsiurBuilder AddMemoryStore(string path = "sys")
        => AddResourceRegistration(
            path,
            _ => new MemoryStore(),
            reuseExistingStore: true);

    /// <summary>Adds a resource constructed through ASP.NET Core dependency injection.</summary>
    public EsiurBuilder AddResource<TResource>(string path)
        where TResource : class, IResource
        => AddResourceRegistration(
            path,
            services => ActivatorUtilities.CreateInstance<TResource>(services),
            reuseExistingStore: false);

    /// <summary>Adds an existing resource instance.</summary>
    public EsiurBuilder AddResource<TResource>(string path, TResource resource)
        where TResource : class, IResource
    {
        ArgumentNullException.ThrowIfNull(resource);
        return AddResourceRegistration(path, _ => resource, reuseExistingStore: false);
    }

    /// <summary>Adds a resource created by an application service factory.</summary>
    public EsiurBuilder AddResource<TResource>(
        string path,
        Func<IServiceProvider, TResource> factory)
        where TResource : class, IResource
    {
        ArgumentNullException.ThrowIfNull(factory);
        return AddResourceRegistration(
            path,
            services => factory(services)
                ?? throw new InvalidOperationException(
                    $"The resource factory for '{path}' returned null."),
            reuseExistingStore: false);
    }

    /// <summary>
    /// Registers and allows an authentication provider under its default protocol name.
    /// </summary>
    public EsiurBuilder UseAuthentication(IAuthenticationProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        return UseAuthentication(_ => provider);
    }

    /// <summary>
    /// Registers and allows a dependency-injected authentication provider.
    /// </summary>
    public EsiurBuilder UseAuthentication<TProvider>()
        where TProvider : class, IAuthenticationProvider
    {
        Services.TryAddSingleton<TProvider>();
        return UseAuthentication(
            services => services.GetRequiredService<TProvider>());
    }

    /// <summary>
    /// Registers and allows an authentication provider factory under the provider's
    /// default protocol name.
    /// </summary>
    public EsiurBuilder UseAuthentication(
        Func<IServiceProvider, IAuthenticationProvider> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        Services.Configure<EsiurOptions>(options =>
            options.AuthenticationProviders.Add(factory));
        return this;
    }

    /// <summary>
    /// Adds server-side password authentication without requiring a custom provider
    /// class. The synchronous lookup should read a cached, precomputed Esiur password
    /// credential and return <see langword="null"/> for an unknown account.
    /// </summary>
    public EsiurBuilder UsePasswordAuthentication(
        Func<string, string, PasswordHash?> findCredential)
    {
        ArgumentNullException.ThrowIfNull(findCredential);
        return UsePasswordAuthentication(
            (_, identity, domain) => findCredential(identity, domain));
    }

    /// <summary>
    /// Adds server-side password authentication with access to the application service
    /// provider. Resolve only singleton/cached services because authentication providers
    /// are host-scoped and credential lookup is synchronous.
    /// </summary>
    public EsiurBuilder UsePasswordAuthentication(
        Func<IServiceProvider, string, string, PasswordHash?> findCredential)
    {
        ArgumentNullException.ThrowIfNull(findCredential);
        return UseAuthentication(services =>
            new CallbackPasswordAuthenticationProvider(
                (identity, domain) => findCredential(services, identity, domain)));
    }

    /// <summary>
    /// Adds session tokens (docs/session-token.md): registers and allows <c>token-sha3-v1</c>
    /// backed by <paramref name="store"/>, so that the node lists the feature <c>SessionToken</c>
    /// and answers <c>Token</c>. Users still sign in once with another protocol, usually
    /// <see cref="UsePasswordAuthentication(Func{string, string, PasswordHash?})"/>, and get a
    /// token there. The <see cref="SessionTokenAuthenticationProvider"/> is a singleton service:
    /// resolve it to revoke an account's tokens (<c>RevokeAll</c>) when its password changes, or
    /// to set a token's attributes.
    /// </summary>
    /// <param name="store">Where the tokens are kept: an <see cref="InMemorySessionTokenStore"/>,
    /// or the application's durable store. Its <c>Find</c> runs during handshakes and should
    /// answer from memory or a cache.</param>
    /// <param name="configure">Changes the policy: lifetimes, idle timeout, cap per account,
    /// <c>CanIssue</c>.</param>
    public EsiurBuilder UseSessionTokens(
        ISessionTokenStore store,
        Action<SessionTokenOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        return UseSessionTokens(_ => store, configure);
    }

    /// <summary>
    /// Adds session tokens with a store made from the application's services. See
    /// <see cref="UseSessionTokens(ISessionTokenStore, Action{SessionTokenOptions}?)"/>.
    /// </summary>
    public EsiurBuilder UseSessionTokens(
        Func<IServiceProvider, ISessionTokenStore> store,
        Action<SessionTokenOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(store);

        Services.TryAddSingleton(services =>
        {
            var options = new SessionTokenOptions();
            configure?.Invoke(options);
            return new SessionTokenAuthenticationProvider(
                store(services) ?? throw new InvalidOperationException(
                    "The session-token store factory returned null."),
                options);
        });

        return UseAuthentication(
            services => services.GetRequiredService<SessionTokenAuthenticationProvider>());
    }

    /// <summary>Registers and allows an encryption provider under its default name.</summary>
    public EsiurBuilder UseEncryption(IEncryptionProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        return UseEncryption(_ => provider);
    }

    /// <summary>Registers and allows a dependency-injected encryption provider.</summary>
    public EsiurBuilder UseEncryption<TProvider>()
        where TProvider : class, IEncryptionProvider
    {
        Services.TryAddSingleton<TProvider>();
        return UseEncryption(
            services => services.GetRequiredService<TProvider>());
    }

    /// <summary>
    /// Registers and allows an encryption provider factory under the provider's default
    /// protocol name.
    /// </summary>
    public EsiurBuilder UseEncryption(
        Func<IServiceProvider, IEncryptionProvider> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        Services.Configure<EsiurOptions>(options =>
            options.EncryptionProviders.Add(factory));
        return this;
    }

    /// <summary>
    /// Runs <paramref name="callback"/> for every accepted WebSocket with its HTTP upgrade
    /// request and the new connection, before any EP data is read
    /// (<see cref="EsiurOptions.WebSocketAccepted"/>). Callbacks run in registration order.
    /// </summary>
    public EsiurBuilder OnWebSocketAccepted(Action<HttpContext, EpConnection> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        Services.Configure<EsiurOptions>(options => options.WebSocketAccepted += callback);
        return this;
    }

    /// <summary>Allows browser WebSocket requests from the specified origins.</summary>
    public EsiurBuilder AllowWebSocketOrigins(params string[] origins)
    {
        ArgumentNullException.ThrowIfNull(origins);
        if (origins.Length == 0)
            throw new ArgumentException("At least one origin is required.", nameof(origins));

        var normalized = origins.Select(EsiurOrigin.Normalize).ToArray();
        Services.Configure<EsiurOptions>(options =>
        {
            foreach (var origin in normalized)
                options.AllowedWebSocketOrigins.Add(origin);
        });
        return this;
    }

    /// <summary>Allows browser WebSocket requests from every origin.</summary>
    public EsiurBuilder AllowAnyWebSocketOrigin()
    {
        Services.Configure<EsiurOptions>(options => options.AllowAnyWebSocketOrigin = true);
        return this;
    }

    private EsiurBuilder AddResourceRegistration(
        string path,
        Func<IServiceProvider, IResource> factory,
        bool reuseExistingStore)
    {
        var normalizedPath = EsiurConfigurationPath.Normalize(path);
        Services.Configure<EsiurOptions>(options =>
            options.Resources.Add(
                new EsiurResourceRegistration(normalizedPath, factory, reuseExistingStore)));
        return this;
    }
}
