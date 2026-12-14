using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Linq;

namespace Esiur.Stores.EntityCore;

/// <summary>
/// Registers an <see cref="EntityStore"/> and the DbContext it serves with dependency injection,
/// for hosts (such as ASP.NET Core with <c>AddEsiur</c>) that put the store in the Warehouse and
/// open it later.
/// </summary>
public static class EntityStoreServiceCollectionExtensions
{
    /// <summary>
    /// Registers a singleton <see cref="EntityStore"/> and an
    /// <see cref="IDbContextFactory{TContext}"/> whose options are built by
    /// <paramref name="configureProvider"/> (the database provider: <c>UseNpgsql</c>,
    /// <c>UseSqlite</c> ...) followed by <c>UseEsiur(store)</c>. The store resolved from the
    /// container has its <see cref="EntityStore.Getter"/> set to create contexts from that factory.
    /// </summary>
    /// <remarks>
    /// The store still has to be put in the Warehouse, under the name its links start with; with
    /// Esiur.AspNetCore: <c>esiur.AddResource("ent", sp =&gt; sp.GetRequiredService&lt;EntityStore&gt;())</c>.
    /// A context can be created at any time, but one that loads or adds Esiur resources works only
    /// once that Warehouse is open. <typeparamref name="TContext"/> needs a constructor taking
    /// <c>DbContextOptions&lt;TContext&gt;</c>. One store per service collection; to serve several
    /// contexts, create the stores yourself, set each <see cref="EntityStore.Getter"/> and call
    /// <c>UseEsiur(store)</c> in each context's options.
    /// </remarks>
    public static IServiceCollection AddEntityStore<TContext>(
        this IServiceCollection services,
        Action<IServiceProvider, DbContextOptionsBuilder> configureProvider)
        where TContext : DbContext
    {
        if (services == null)
            throw new ArgumentNullException(nameof(services));
        if (configureProvider == null)
            throw new ArgumentNullException(nameof(configureProvider));

        if (services.Any(descriptor => descriptor.ServiceType == typeof(EntityStore)))
            throw new InvalidOperationException(
                "An EntityStore is already registered with this service collection.");

        var store = new EntityStore();

        services.AddDbContextFactory<TContext>((provider, options) =>
        {
            configureProvider(provider, options);
            options.UseEsiur(store);
        });

        // The getter is set when the store is resolved, which a host does before it opens the
        // Warehouse, not when a context's options are first built, which may be later.
        services.AddSingleton(provider =>
        {
            var factory = provider.GetRequiredService<IDbContextFactory<TContext>>();
            store.Getter = factory.CreateDbContext;
            return store;
        });

        return services;
    }
}
