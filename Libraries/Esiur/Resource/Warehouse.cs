/*
 
Copyright (c) 2017 Ahmed Kh. Zamil

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.

*/

using Esiur.Core;
using Esiur.Data;
using Esiur.Data.Types;
using Esiur.Misc;
using Esiur.Net.Packets;
using Esiur.Protocol;
using Esiur.Proxy;
using Esiur.Security.Authority;
using Esiur.Security.Cryptography;
using Esiur.Security.Management;
using Esiur.Security.Permissions;
using Esiur.Security.RateLimiting;
using Org.BouncyCastle.Asn1.Cms;
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Esiur.Resource;

// Central Resources Manager
public class Warehouse
{

    public static Warehouse Default = new Warehouse();

    //static byte prefixCounter;

    ConcurrentDictionary<uint, WeakReference<IResource>> _resources = new ConcurrentDictionary<uint, WeakReference<IResource>>();
    ConcurrentDictionary<IStore, List<WeakReference<IResource>>> _stores = new ConcurrentDictionary<IStore, List<WeakReference<IResource>>>();

    // Memoizes Tru.FromType results, which are reflection-heavy and recomputed for every
    // array element, record property and tuple field during serialization. Tru instances
    // are immutable once constructed, so caching and sharing them per warehouse is safe.
    internal ConcurrentDictionary<Type, Esiur.Data.Tru> TypeRepresentationCache
        = new ConcurrentDictionary<Type, Esiur.Data.Tru>();

    volatile int _resourceCounter = 0;
    volatile int _typeDefsCounter = 0;


    //KeyList<TypeDefKind, KeyList<uint, LocalTypeDef>> _localTypeDefs
    //    = new KeyList<TypeDefKind, KeyList<uint, LocalTypeDef>>()
    //    {
    //        [TypeDefKind.Resource] = new KeyList<uint, LocalTypeDef>(),
    //        [TypeDefKind.Record] = new KeyList<uint, LocalTypeDef>(),
    //        [TypeDefKind.Enum] = new KeyList<uint, LocalTypeDef>(),
    //    };

    KeyList<ulong, TypeDef> _localTypeDefs
        = new KeyList<ulong, TypeDef>();


    KeyList<string, KeyList<ulong, RemoteTypeDef>> _remoteTypeDefs
        = new KeyList<string, KeyList<ulong, RemoteTypeDef>>();

    // Domain -> Kind -> Type Name -> Proxy Type
    KeyList<string, KeyList<TypeDefKind, KeyList<string, Type>>> _proxyTypeDefs = new();


    readonly ConcurrentDictionary<string, IAuthenticationProvider> _authenticationProviders
        = new ConcurrentDictionary<string, IAuthenticationProvider>(StringComparer.Ordinal);
    readonly ConcurrentDictionary<string, IEncryptionProvider> _encryptionProviders
        = new ConcurrentDictionary<string, IEncryptionProvider>(StringComparer.Ordinal);
    readonly ConcurrentDictionary<Type, IResourceManager> _resourceManagers
        = new ConcurrentDictionary<Type, IResourceManager>();
    readonly ConcurrentDictionary<Type, byte> _defaultResourceManagerTypes
        = new ConcurrentDictionary<Type, byte>();
    readonly ConcurrentDictionary<string, RatePolicy> _ratePolicies
        = new ConcurrentDictionary<string, RatePolicy>(StringComparer.Ordinal);


    object _typeDefsLock = new object();

    readonly object _warehouseLifecycleLock = new object();
    readonly SemaphoreSlim _warehouseLifecycleGate = new SemaphoreSlim(1, 1);
    volatile bool _warehouseIsOpen = false;
    bool _warehouseRequiresTermination = false;

    public delegate void StoreEvent(IStore store);
    public event StoreEvent StoreConnected;
    public event StoreEvent StoreDisconnected;

    public delegate AsyncReply<IStore> ProtocolInstance(string name, IResourceContext resourceContext);

    public KeyList<string, ProtocolInstance> Protocols { get; } = new KeyList<string, ProtocolInstance>();

    /// <summary>
    /// Runtime settings for this Warehouse.
    /// </summary>
    public WarehouseConfiguration Configuration { get; }

    /// <summary>Indicates whether this Warehouse is currently open.</summary>
    public bool IsOpen
    {
        get
        {
            lock (_warehouseLifecycleLock)
                return _warehouseIsOpen;
        }
    }

    private Regex urlRegex = new Regex(@"^(?:([\S]*)://([^/]*)/?)");


    public void RegisterAuthenticationProvider(IAuthenticationProvider provider)
    {
        if (provider == null)
            throw new ArgumentNullException(nameof(provider));

        RegisterAuthenticationProvider(provider.DefaultName, provider);
    }

    public void RegisterAuthenticationProvider(string name, IAuthenticationProvider provider)
    {
        if (string.IsNullOrWhiteSpace(name)
            || !string.Equals(name, name.Trim(), StringComparison.Ordinal))
            throw new ArgumentException("An authentication provider name is required.", nameof(name));
        if (provider == null)
            throw new ArgumentNullException(nameof(provider));
        if (!_authenticationProviders.TryAdd(name, provider))
            throw new InvalidOperationException(
                $"An authentication provider named `{name}` is already registered.");
    }

    /// <summary>Removes an authentication provider only when the same instance is registered.</summary>
    public bool UnregisterAuthenticationProvider(string name, IAuthenticationProvider provider)
        => !string.IsNullOrWhiteSpace(name)
            && provider != null
            && ((ICollection<KeyValuePair<string, IAuthenticationProvider>>)_authenticationProviders)
                .Remove(new KeyValuePair<string, IAuthenticationProvider>(name, provider));

    /// <summary>
    /// Registers an encryption provider using its default protocol name.
    /// </summary>
    public void RegisterEncryptionProvider(IEncryptionProvider provider)
    {
        if (provider == null)
            throw new ArgumentNullException(nameof(provider));

        RegisterEncryptionProvider(provider.DefaultName, provider);
    }

    /// <summary>
    /// Registers an encryption provider under a protocol name used during session negotiation.
    /// </summary>
    public void RegisterEncryptionProvider(string name, IEncryptionProvider provider)
    {
        if (string.IsNullOrWhiteSpace(name)
            || !string.Equals(name, name.Trim(), StringComparison.Ordinal))
            throw new ArgumentException("An encryption provider name is required.", nameof(name));
        if (provider == null)
            throw new ArgumentNullException(nameof(provider));
        if (!_encryptionProviders.TryAdd(name, provider))
            throw new InvalidOperationException($"An encryption provider named `{name}` is already registered.");
    }

    /// <summary>Removes an encryption provider only when the same instance is registered.</summary>
    public bool UnregisterEncryptionProvider(string name, IEncryptionProvider provider)
        => !string.IsNullOrWhiteSpace(name)
            && provider != null
            && ((ICollection<KeyValuePair<string, IEncryptionProvider>>)_encryptionProviders)
                .Remove(new KeyValuePair<string, IEncryptionProvider>(name, provider));


    /// <summary>
    /// Registers a manager instance by its concrete type. Type attributes and
    /// ResourceContext bindings can only reference instances registered here.
    /// </summary>
    public void RegisterManager(IResourceManager manager, bool useAsDefault = false)
    {
        if (manager == null)
            throw new ArgumentNullException(nameof(manager));

        var managerType = manager.GetType();
        var categoryCount =
            (manager is IPermissionsManager ? 1 : 0) +
            (manager is IRateControlManager ? 1 : 0) +
            (manager is IAuditingManager ? 1 : 0);

        if (categoryCount == 0)
            throw new ArgumentException(
                $"Manager `{managerType}` does not implement a supported manager category.",
                nameof(manager));
        if (categoryCount > 1)
            throw new ArgumentException(
                $"Manager `{managerType}` must implement exactly one manager category.",
                nameof(manager));

        if (!_resourceManagers.TryAdd(managerType, manager))
            throw new InvalidOperationException(
                $"A resource manager of type `{managerType}` is already registered.");

        if (useAsDefault)
            _defaultResourceManagerTypes.TryAdd(managerType, 0);
    }

    public void RegisterManager<TManager>(TManager manager, bool useAsDefault = false)
        where TManager : class, IResourceManager
        => RegisterManager((IResourceManager)manager, useAsDefault);

    public TManager RegisterManager<TManager>(bool useAsDefault = false)
        where TManager : class, IResourceManager, new()
    {
        var manager = new TManager();
        RegisterManager(manager, useAsDefault);
        return manager;
    }

    /// <summary>
    /// Compatibility registration for Warehouse-wide permissions. Registered
    /// permission managers are defaults, matching the original API's intent.
    /// </summary>
    public void RegisterPermissionsManager(IPermissionsManager manager)
        => RegisterManager(manager, true);

    public void RegisterPermissionsManager(
        IPermissionsManager manager,
        bool useAsDefault)
        => RegisterManager(manager, useAsDefault);

    public void RegisterRateControlManager(IRateControlManager manager, bool useAsDefault = false)
        => RegisterManager(manager, useAsDefault);

    public void RegisterAuditingManager(IAuditingManager manager, bool useAsDefault = false)
        => RegisterManager(manager, useAsDefault);

    /// <summary>
    /// Enables or disables a registered manager as a Warehouse-wide default.
    /// Multiple defaults may be enabled for the same manager category.
    /// </summary>
    public void SetDefaultManager(Type managerType, bool enabled = true)
    {
        if (managerType == null)
            throw new ArgumentNullException(nameof(managerType));
        if (!_resourceManagers.ContainsKey(managerType))
            throw new InvalidOperationException(
                $"Resource manager `{managerType}` is not registered.");
        if (!enabled && typeof(NamedRateControlManager).IsAssignableFrom(managerType))
            throw new InvalidOperationException(
                "The built-in named rate-control manager cannot be disabled.");

        if (enabled)
            _defaultResourceManagerTypes.TryAdd(managerType, 0);
        else
            _defaultResourceManagerTypes.TryRemove(managerType, out _);
    }

    public void SetDefaultManager<TManager>(bool enabled = true)
        where TManager : IResourceManager
        => SetDefaultManager(typeof(TManager), enabled);

    public IResourceManager? TryGetManager(Type managerType)
        => managerType != null && _resourceManagers.TryGetValue(managerType, out var manager)
            ? manager
            : null;

    public TManager? TryGetManager<TManager>() where TManager : class, IResourceManager
        => TryGetManager(typeof(TManager)) as TManager;

    public bool RemoveManager(Type managerType)
    {
        if (managerType == null)
            return false;
        if (typeof(NamedRateControlManager).IsAssignableFrom(managerType))
            return false;

        _defaultResourceManagerTypes.TryRemove(managerType, out _);
        return _resourceManagers.TryRemove(managerType, out _);
    }

    public Type[] GetRegisteredManagerTypes()
        => _resourceManagers.Keys.OrderBy(type => type.FullName, StringComparer.Ordinal).ToArray();

    public IResourceManager[] GetDefaultManagers()
        => _defaultResourceManagerTypes.Keys
            .OrderBy(type => type.FullName, StringComparer.Ordinal)
            .Select(type => TryGetManager(type))
            .Where(manager => manager != null)
            .ToArray()!;

    internal bool IsRegisteredManager(IResourceManager manager)
        => manager != null &&
           _resourceManagers.TryGetValue(manager.GetType(), out var registered) &&
           ReferenceEquals(manager, registered);

    internal IResourceManager[] ResolveResourceManagers(
        Type resourceType,
        IResourceContext resourceContext)
    {
        if (resourceType == null)
            throw new ArgumentNullException(nameof(resourceType));

        var resolved = new List<IResourceManager>();
        var baseType = ResourceProxy.GetBaseType(resourceType);

        foreach (var attribute in baseType
            .GetCustomAttributes(typeof(ResourceManagerAttribute), true)
            .OfType<ResourceManagerAttribute>())
        {
            var manager = TryGetManager(attribute.ManagerType);
            if (manager == null)
                throw new InvalidOperationException(
                    $"Resource manager `{attribute.ManagerType}` declared by `{baseType}` is not registered.");

            if (!resolved.Any(existing => ReferenceEquals(existing, manager)))
                resolved.Add(manager);
        }

        if (resourceContext is IResourceManagersContext managerContext)
        {
            foreach (var manager in managerContext.ResourceManagers ?? Array.Empty<IResourceManager>())
            {
                if (manager == null)
                    throw new InvalidOperationException("A ResourceContext supplied a null manager.");
                if (!IsRegisteredManager(manager))
                    throw new InvalidOperationException(
                        $"Resource manager `{manager.GetType()}` supplied by ResourceContext is not registered with this Warehouse.");

                if (!resolved.Any(existing => ReferenceEquals(existing, manager)))
                    resolved.Add(manager);
            }
        }

        return resolved.ToArray();
    }

    /// <summary>
    /// Asks every applicable manager using independent deny-overrides aggregation
    /// for permissions, rate control and auditing.
    /// </summary>
    public ResourceManagerEvaluation EvaluateManagers(
        ResourceManagerContext context,
        IEnumerable<IResourceManager>? resourceManagers = null)
    {
        if (context == null)
            throw new ArgumentNullException(nameof(context));
        if (!ReferenceEquals(context.Warehouse, this))
            throw new ArgumentException(
                "The manager context belongs to another Warehouse.",
                nameof(context));

        var localManagers = resourceManagers?.ToArray()
            ?? context.Resource?.Instance?.Managers.ToArray()
            ?? Array.Empty<IResourceManager>();

        var managers = new List<IResourceManager>();
        foreach (var manager in GetDefaultManagers().Concat(localManagers))
            if (manager != null && !managers.Any(existing => ReferenceEquals(existing, manager)))
                managers.Add(manager);

        var permissionsAllowed = false;
        var permissionsDenied = false;
        var rateAllowed = false;
        var rateDenied = false;
        var auditingAllowed = false;
        var auditingDenied = false;
        var delay = TimeSpan.Zero;
        string permissionsReason = null;
        string rateReason = null;
        string auditingReason = null;

        foreach (var manager in managers)
        {
            var registered = IsRegisteredManager(manager);
            context.Delay = TimeSpan.Zero;
            context.DenialReason = null;

            try
            {
                if (!registered)
                    throw new InvalidOperationException(
                        $"Resource manager `{manager.GetType()}` is not registered with this Warehouse.");

                if (manager is IPermissionsManager permissionsManager)
                {
                    var ruling = permissionsManager.Applicable(
                        context.Resource,
                        context.Session,
                        context.Action,
                        context.Member,
                        context.Inquirer);

                    permissionsDenied |= ruling == Ruling.Denied;
                    permissionsAllowed |= ruling == Ruling.Allowed;
                    if (ruling == Ruling.Denied && permissionsReason == null)
                        permissionsReason = context.DenialReason
                            ?? $"Permissions manager `{manager.GetType().Name}` denied the operation.";
                }
                else if (manager is IRateControlManager rateControlManager)
                {
                    var ruling = rateControlManager.Applicable(context);
                    rateDenied |= ruling == Ruling.Denied;
                    rateAllowed |= ruling == Ruling.Allowed;
                    if (context.Delay > delay)
                        delay = context.Delay;
                    if (ruling == Ruling.Denied && rateReason == null)
                        rateReason = context.DenialReason
                            ?? $"Rate-control manager `{manager.GetType().Name}` denied the operation.";
                }
                else if (manager is IAuditingManager auditingManager)
                {
                    var ruling = auditingManager.Applicable(context);
                    auditingDenied |= ruling == Ruling.Denied;
                    auditingAllowed |= ruling == Ruling.Allowed;
                    if (ruling == Ruling.Denied && auditingReason == null)
                        auditingReason = context.DenialReason
                            ?? $"Auditing manager `{manager.GetType().Name}` denied the operation.";
                }
            }
            catch (Exception exception)
            {
                Global.Log(
                    "ResourceManager",
                    LogType.Error,
                    $"Manager `{manager.GetType()}` failed while evaluating `{context.Action}`: {exception}");

                if (manager is IPermissionsManager)
                {
                    permissionsDenied = true;
                    permissionsReason ??= "A permissions manager failed while evaluating the operation.";
                }
                else if (manager is IRateControlManager)
                {
                    rateDenied = true;
                    rateReason ??= "A rate-control manager failed while evaluating the operation.";
                }
                else if (manager is IAuditingManager)
                {
                    auditingDenied = true;
                    auditingReason ??= "An auditing manager failed while evaluating the operation.";
                }
            }
        }

        var permissions = permissionsDenied
            ? Ruling.Denied
            : permissionsAllowed
                ? Ruling.Allowed
                : DefaultPermissions(context.Action);
        var rateControl = rateDenied
            ? Ruling.Denied
            : rateAllowed ? Ruling.Allowed : Ruling.DontCare;
        var auditing = auditingDenied
            ? Ruling.Denied
            : auditingAllowed ? Ruling.Allowed : Ruling.DontCare;

        context.Delay = delay;
        context.DenialReason = permissions == Ruling.Denied
            ? permissionsReason
            : auditing == Ruling.Denied
                ? auditingReason
                : rateReason;

        return new ResourceManagerEvaluation(
            permissions,
            rateControl,
            auditing,
            delay,
            permissionsReason,
            rateReason,
            auditingReason);
    }

    internal Ruling EvaluatePermissions(
        ResourceManagerContext context,
        IEnumerable<IResourceManager> resourceManagers)
    {
        if (context == null)
            throw new ArgumentNullException(nameof(context));
        if (!ReferenceEquals(context.Warehouse, this))
            throw new ArgumentException(
                "The manager context belongs to another Warehouse.",
                nameof(context));

        var managers = new List<IPermissionsManager>();
        foreach (var manager in GetDefaultManagers()
            .Concat(resourceManagers ?? Array.Empty<IResourceManager>())
            .OfType<IPermissionsManager>())
            if (!managers.Any(existing => ReferenceEquals(existing, manager)))
                managers.Add(manager);

        var allowed = false;
        var denied = false;

        foreach (var manager in managers)
        {
            try
            {
                if (!IsRegisteredManager(manager))
                    throw new InvalidOperationException(
                        $"Resource manager `{manager.GetType()}` is not registered with this Warehouse.");

                var ruling = manager.Applicable(
                    context.Resource,
                    context.Session,
                    context.Action,
                    context.Member,
                    context.Inquirer);
                denied |= ruling == Ruling.Denied;
                allowed |= ruling == Ruling.Allowed;
            }
            catch (Exception exception)
            {
                denied = true;
                Global.Log(
                    "ResourceManager",
                    LogType.Error,
                    $"Permissions manager `{manager.GetType()}` failed while evaluating `{context.Action}`: {exception}");
            }
        }

        return denied
            ? Ruling.Denied
            : allowed ? Ruling.Allowed : DefaultPermissions(context.Action);
    }

    internal static Ruling DefaultPermissions(ActionType action)
        => action == ActionType.GetProperty
           || action == ActionType.ViewTypeDef
           || action == ActionType.ReceiveEvent
           || action == ActionType.Attach
           || action == ActionType.Execute
           || action == ActionType.Detach
           || action == ActionType.Subscribe
           || action == ActionType.Unsubscribe
           || action == ActionType.PullStream
           || action == ActionType.TerminateExecution
           || action == ActionType.HaltExecution
           || action == ActionType.ResumeExecution
            ? Ruling.Allowed
            : Ruling.Denied;

    /// <summary>
    /// Registers a named rate policy referenced by RateControl attributes.
    /// </summary>
    public void AddRatePolicy(RatePolicy policy)
    {
        if (policy == null)
            throw new ArgumentNullException(nameof(policy));
        if (string.IsNullOrWhiteSpace(policy.Name))
            throw new ArgumentException("The rate policy must have a name.", nameof(policy));
        if (!_ratePolicies.TryAdd(policy.Name, policy))
            throw new InvalidOperationException($"A rate policy named `{policy.Name}` is already registered.");
    }

    /// <summary>
    /// Registers a policy under the supplied name.
    /// </summary>
    public void AddRatePolicy(string name, RatePolicy policy)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("A rate policy name is required.", nameof(name));
        if (policy == null)
            throw new ArgumentNullException(nameof(policy));

        policy.Name = name;
        AddRatePolicy(policy);
    }

    public RatePolicy? TryGetRatePolicy(string name)
        => !string.IsNullOrWhiteSpace(name) && _ratePolicies.TryGetValue(name, out var policy)
            ? policy
            : null;

    public bool RemoveRatePolicy(string name)
        => !string.IsNullOrWhiteSpace(name) && _ratePolicies.TryRemove(name, out _);

    public IAuthenticationProvider GetAuthenticationProvider(string name)
    {
        if (_authenticationProviders.TryGetValue(name, out var provider))
            return provider;
        throw new Exception("Authentication provider not found.");
    }

    public IAuthenticationProvider? TryGetAuthenticationProvider(string name)
    {
        if (!string.IsNullOrWhiteSpace(name)
            && _authenticationProviders.TryGetValue(name, out var provider))
            return provider;

        return null;
    }

    /// <summary>
    /// Gets a registered encryption provider or throws when the protocol is unavailable.
    /// </summary>
    public IEncryptionProvider GetEncryptionProvider(string name)
    {
        if (TryGetEncryptionProvider(name) is { } provider)
            return provider;

        throw new InvalidOperationException($"Encryption provider `{name}` was not found.");
    }

    /// <summary>
    /// Attempts to get a registered encryption provider by protocol name.
    /// </summary>
    public IEncryptionProvider? TryGetEncryptionProvider(string name)
        => !string.IsNullOrWhiteSpace(name)
            && _encryptionProviders.TryGetValue(name, out var provider)
                ? provider
                : null;

    /// <summary>
    /// Returns a snapshot of encryption protocol names registered in this Warehouse.
    /// </summary>
    public string[] GetEncryptionProviderNames()
        => _encryptionProviders.Keys.OrderBy(x => x, StringComparer.Ordinal).ToArray();


    public Warehouse() : this(new WarehouseConfiguration())
    {
    }

    public Warehouse(WarehouseConfiguration configuration)
    {
        Configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));

        RegisterManager(new NamedRateControlManager(), true);

        Protocols.Add("EP",
            async (name, context)
            => await New<EpConnection>(name, context));

        //new LocalTypeDef(typeof(EpAuthPacketIAuthHeader), this);
        //new LocalTypeDef(typeof(EpAuthPacketIAuthDestination), this);
        //new LocalTypeDef(typeof(EpAuthPacketIAuthFormat), this);
    }


    /// <summary>
    /// Get a store by its name.
    /// </summary>
    /// <param name="name">Store instance name</param>
    /// <returns></returns>
    public IStore GetStore(string name)
    {
        foreach (var s in _stores)
            if (s.Key.Instance.Name == name)
                return s.Key;
        return null;
    }

    public WeakReference<IResource>[] Resources => _resources.Values.ToArray();

    /// <summary>
    /// Get a resource by instance Id.
    /// </summary>
    /// <param name="id">Instance Id</param>
    /// <returns></returns>
    public AsyncReply<IResource> GetById(uint id)
    {
        if (_resources.ContainsKey(id))
        {
            IResource r;
            if (_resources[id].TryGetTarget(out r))
                return new AsyncReply<IResource>(r);
            else
                return new AsyncReply<IResource>(null);
        }
        else
            return new AsyncReply<IResource>(null);
    }

    //void LoadGenerated()
    //{
    //    foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
    //    {
    //        var generatedType = assembly.GetType("Esiur.Generated");
    //        if (generatedType != null)
    //        {
    //            var resourceTypes = (Type[])generatedType.GetProperty("Resources").GetValue(null);
    //            foreach (var t in resourceTypes)
    //            {
    //                RegisterTypeDef(new TypeDef(t));
    //            }

    //            var recordTypes = (Type[])generatedType.GetProperty("Records").GetValue(null);
    //            foreach (var t in recordTypes)
    //            {
    //                RegisterTypeDef(new TypeDef(t));
    //            }

    //            var enumsTypes = (Type[])generatedType.GetProperty("Enums").GetValue(null);
    //            foreach (var t in enumsTypes)
    //            {
    //                RegisterTypeDef(new TypeDef(t));
    //            }
    //        }
    //    }
    //}

    /// <summary>
    /// Open the warehouse.
    /// This function issues the initialize trigger to all stores and resources.
    /// </summary>
    /// <returns>True, if no problem occurred.</returns>
    public async AsyncReply<bool> Open()
    {
        await _warehouseLifecycleGate.WaitAsync();
        try
        {
            lock (_warehouseLifecycleLock)
            {
                if (_warehouseIsOpen || _warehouseRequiresTermination)
                    return false;

                _warehouseIsOpen = true;
                _warehouseRequiresTermination = true;
            }

            try
            {
                // Load generated models
                //LoadGenerated();

                var resSnap = _resources.Select(x =>
                {
                    IResource r;
                    if (x.Value.TryGetTarget(out r))
                        return r;
                    else
                        return null;
                }).Where(r => r != null).ToArray();

                foreach (var r in resSnap)
                {
                    //IResource r;
                    //if (rk.Value.TryGetTarget(out r))
                    //{
                    var rt = await r.Handle(ResourceOperation.Initialize);
                    //if (!rt)
                    //  return false;

                    if (!rt)
                    {
                        Global.Log("Warehouse", LogType.Warning, $"Resource failed at Initialize {r.Instance.Name} [{r.Instance.Definition.Name}]");
                    }
                    //}
                }

                foreach (var r in resSnap)
                {
                    var rt = await r.Handle(ResourceOperation.SystemReady);
                    if (!rt)
                    {
                        Global.Log("Warehouse", LogType.Warning, $"Resource failed at SystemInitialized {r.Instance.Name} [{r.Instance.Definition.Name}]");
                    }
                }

                return true;
            }
            catch
            {
                lock (_warehouseLifecycleLock)
                    _warehouseIsOpen = false;
                throw;
            }
        }
        finally
        {
            _warehouseLifecycleGate.Release();
        }
    }

    /// <summary>
    /// Close the warehouse.
    /// This function issues terminate trigger to all resources and stores.
    /// </summary>
    /// <returns>True, if no problem occurred.</returns>
    public async AsyncReply<bool> Close()
    {
        await _warehouseLifecycleGate.WaitAsync();
        try
        {
            lock (_warehouseLifecycleLock)
            {
                if (!_warehouseRequiresTermination)
                    return false;

                // Resources added after this point must not initialize while the
                // existing graph is terminating.
                _warehouseIsOpen = false;
            }

            // Use the same stable resource graph for both shutdown phases. Stores are
            // also retained by _stores, so include that registry in case its weak
            // _resources entry was concurrently removed or became unavailable.
            var resources = SnapshotResources();

            // Every Terminate callback must settle before SystemTerminated starts.
            // Each phase captures failures per resource so one synchronous throw or
            // failed reply cannot prevent the remaining callbacks from running.
            var terminate = await SettleOperation(resources, ResourceOperation.Terminate);
            var systemTerminated = await SettleOperation(resources, ResourceOperation.SystemTerminated);

            var errors = terminate.Errors.Concat(systemTerminated.Errors).ToArray();
            if (errors.Length == 1)
                throw errors[0];
            if (errors.Length > 1)
                throw new AggregateException(
                    "One or more resources failed while closing the warehouse.",
                    errors);

            return terminate.Success && systemTerminated.Success;
        }
        finally
        {
            lock (_warehouseLifecycleLock)
            {
                _warehouseIsOpen = false;
                _warehouseRequiresTermination = false;
            }

            _warehouseLifecycleGate.Release();
        }
    }

    private IResource[] SnapshotResources()
    {
        var resources = new HashSet<IResource>(ResourceReferenceComparer.Instance);

        foreach (var resource in _resources.Values)
            if (resource.TryGetTarget(out var target))
                resources.Add(target);

        foreach (var store in _stores.Keys)
            resources.Add(store);

        return resources.ToArray();
    }

    private static async Task<(bool Success, Exception[] Errors)> SettleOperation(
        IResource[] resources,
        ResourceOperation operation)
    {
        var pending = resources
            .Select(resource => SettleResourceOperation(resource, operation))
            .ToArray();
        var outcomes = await Task.WhenAll(pending);

        return (
            outcomes.All(outcome => outcome.Success),
            outcomes
                .Where(outcome => outcome.Error != null)
                .Select(outcome => outcome.Error!)
                .ToArray());
    }

    private static async Task<(bool Success, Exception? Error)> SettleResourceOperation(
        IResource resource,
        ResourceOperation operation)
    {
        try
        {
            var reply = resource.Handle(operation)
                ?? throw new InvalidOperationException(
                    $"Resource `{resource.GetType().FullName}` returned no reply for `{operation}`.");
            return (await reply, null);
        }
        catch (Exception exception)
        {
            return (false, exception);
        }
    }

    private sealed class ResourceReferenceComparer : IEqualityComparer<IResource>
    {
        internal static readonly ResourceReferenceComparer Instance = new ResourceReferenceComparer();

        public bool Equals(IResource x, IResource y) => ReferenceEquals(x, y);

        public int GetHashCode(IResource resource) => RuntimeHelpers.GetHashCode(resource);
    }


    public async AsyncReply<IResource> Query(string path)
    {
        var p = path.Trim().TrimStart('/').Split('/');

        foreach (var store in _stores.Keys)
        {
            if (p[0] == store.Instance.Name)
            {
                if (p.Length == 1)
                    return store;

                var res = await store.Get(String.Join("/", p.Skip(1).ToArray()));
                if (res != null)
                    return res;

                return null;
            }
        }

        return null;
    }

    /// <summary>
    /// Get a resource by its path.
    /// Resource path is sperated by '/' character, e.g. "system/http".
    /// </summary>
    /// <remarks>
    /// A URL such as <c>ep://host/sys/service</c> opens a new connection every time, even when one
    /// to the same host is open, because the context (identity, authentication, encryption,
    /// transport) decides what the connection may do and is not compared. If the lookup of the
    /// path fails, that connection is removed. To resolve several paths over one connection, get
    /// the connection once, <c>Get&lt;EpConnection&gt;("ep://host", context)</c>, and call its
    /// <c>Get(path)</c>; the server's per-address connection limits count connections, not paths.
    /// </remarks>
    /// <param name="path"></param>
    /// <returns>Resource instance.</returns>
    public async AsyncReply<T> Get<T>(string path, IResourceContext resourceContext = null)
        where T : IResource
    {

        if (urlRegex.IsMatch(path))
        {

            var url = urlRegex.Split(path);

            if (Protocols.ContainsKey(url[1]))
            {
                if (!_warehouseIsOpen)
                    await Open();

                var handler = Protocols[url[1]];
                var store = await handler(url[2], resourceContext);

                try
                {
                    if (url[3].Length > 0 && url[3] != "")
                        return (T)await store.Get(url[3]);
                    else
                        return (T)store;
                }
                catch
                {
                    Remove(store);
                    throw;
                }
            }
        }

        var res = await Query(path);

        if (res == null)
            return default(T);
        else
            return (T)res;

    }

    /// <summary>
    /// Put a resource in the warehouse.
    /// </summary>
    /// <param name="name">Resource name.</param>
    /// <param name="resource">Resource instance.</param>
    /// <param name="store">IStore that manages the resource. Can be null if the resource is a store.</param>
    /// <param name="parent">Parent resource. if not presented the store becomes the parent for the resource.</param>
    public async AsyncReply<T> Put<T>(string path, T resource, IResourceContext resourceContext = null) where T : IResource
    {
        if (resource.Instance != null)
            throw new Exception("Resource already initialized.");

        if (string.IsNullOrEmpty(path))
            throw new ArgumentNullException("Invalid path.");

        var location = path.TrimStart('/').Split('/');

        IStore store = null;
        //IResource parent = null;

        var instanceName = location.Last();

        if (location.Length == 1)
        {
            if (!(resource is IStore))
                throw new Exception("Resource is not a store, root level path is not allowed.");

            store = (IStore)resource;
        }
        else
        {

            // get parent
            var parent = await Get<IResource>(string.Join("/", location.Take(location.Length - 1)));

            if (parent == null)
            {
                // Stores may expose hierarchical links without materializing every
                // intermediate path segment (for example, database/Type/42).
                // In that case the root store still owns the complete relative path.
                var root = await Get<IResource>(location[0]);
                if (root is not IStore rootStore)
                    throw new Exception("Can't find parent or root store.");

                store = rootStore;
            }
            else
            {
                store = parent.Instance.Store;// GetStore(location[0]);
            }

            //if (store == null)
            //    throw new Exception("Store not found.");
        }

        var resourceReference = new WeakReference<IResource>(resource);
        var resourceManagers = ResolveResourceManagers(resource.GetType(), resourceContext);

        var resourceId = (uint)Interlocked.Increment(ref _resourceCounter);

        resource.Instance = new Instance(
            this,
            resourceId,
            instanceName,
            resource,
            store,
            resourceContext?.Age ?? 0,
            string.Join("/", location));

        resource.Instance.Managers.AddRange(resourceManagers);

        if (resourceContext?.Attributes != null)
            resource.Instance.SetAttributes(resourceContext.Attributes);

        try
        {
            if (resource is IStore)
                _stores.TryAdd(resource as IStore, new List<WeakReference<IResource>>());
            else if ((IResource)resource != store)
            {
                if (!await store.Put(resource, string.Join("/", location.Skip(1).ToArray())))
                    throw new Exception("Store failed to put the resource.");
            }

            var t = resource.GetType();
            Global.Counters["T-" + t.Namespace + "." + t.Name]++;

            _resources.TryAdd(resource.Instance.Id, resourceReference);

            if (_warehouseIsOpen)
            {
                await resource.Handle(ResourceOperation.Initialize, resourceContext);
                if (resource is IStore)
                    await resource.Handle(ResourceOperation.Open, resourceContext);
            }

            if (resource is IStore)
                StoreConnected?.Invoke(resource as IStore);

        }
        catch
        {
            Remove(resource);
            throw;
        }

        return resource;

    }

    public T Create<T>(Map<string, object> properties = null)
    {
        return (T)Create(typeof(T), properties);
    }

    public IResource CreateFromIndexedProperties(Type type, Map<ushort, object> properties)
    {
        type = ResourceProxy.GetProxy(type);
        var res = Activator.CreateInstance(type) as IResource;

        if (properties != null)
        {
            var typeDef = GetLocalTypeDefByType(type);
            foreach (var p in properties)
            {
                var pi = typeDef.GetPropertyDefByIndex(p.Key).PropertyInfo;

                if (pi != null)
                {
                    if (pi.CanWrite)
                    {
                        try
                        {
                            pi.SetValue(res, p.Value);
                        }
                        catch (Exception ex)
                        {
                            Global.Log(ex);
                        }
                    }
                }
            }
        }


        return res;
    }

    public IResource Create(Type type, Map<string, object> properties)
    {
        type = ResourceProxy.GetProxy(type);
        var res = Activator.CreateInstance(type) as IResource;

        if (properties != null)
        {

            foreach (var p in properties)
            {
                var pi = type.GetProperty(p.Key, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                if (pi != null)
                {
                    if (pi.CanWrite)
                    {
                        try
                        {
                            pi.SetValue(res, p.Value);
                        }
                        catch (Exception ex)
                        {
                            Global.Log(ex);
                        }
                    }
                }
                else
                {
                    var fi = type.GetField(p.Key, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                    if (fi != null)
                    {
                        try
                        {
                            fi.SetValue(res, p.Value);
                        }
                        catch (Exception ex)
                        {
                            Global.Log(ex);
                        }
                    }
                }
            }
        }

        return res;
    }

    public async AsyncReply<IResource> New(Type type, string path, IResourceContext resourceContext)
    {
        var res = Create(type, resourceContext?.Properties);
        return await Put(path, res, resourceContext);
    }

    public async AsyncReply<T> New<T>(string path, IResourceContext resourceContext = null)
        where T : IResource
    {
        return (T)(await New(typeof(T), path, resourceContext));
    }


    public Type TryGetProxyType(TypeDefKind kind, string domain, string name)
    {
        if (!_proxyTypeDefs.ContainsKey(domain))
            return null;

        if (!_proxyTypeDefs[domain].ContainsKey(kind))
            return null;

        if (!_proxyTypeDefs[domain][kind].ContainsKey(name))
            return null;

        return _proxyTypeDefs[domain][kind][name];
    }

    public Type GetProxyType(TypeDefKind kind, string domain, string name)
    {
        if (!_proxyTypeDefs.ContainsKey(domain))
            throw new Exception($"No proxy types registered for domain {domain}.");


        if (!_proxyTypeDefs[domain].ContainsKey(kind))
            throw new Exception($"No proxy types registered for kind {kind} in domain {domain}.");

        if (!_proxyTypeDefs[domain][kind].ContainsKey(name))
           throw new Exception($"No proxy type registered with name {name} for kind {kind} in domain {domain}.");


        return _proxyTypeDefs[domain][kind][name];
    }


    public void RegisterProxyType(Type type)
    {
        // make sure the type has remote attribute
        var remoteAttr = type.GetCustomAttribute<RemoteAttribute>();

        if (remoteAttr == null)
            throw new Exception("Proxy type must have Remote attribute.");

        //@TODO should add this check t the RemoteAttribute class and use it here, but for now, we will just check the domain and full name format here.
        if (!remoteAttr.AreValidDomains())
            throw new Exception("Invalid domain in Remote attribute.");

        if (!remoteAttr.IsValidFullName())
            throw new Exception("Invalid full name in Remote attribute.");


        // make sure the type implements IResource or IRecord
        if (Codec.ImplementsInterface(type, typeof(IRecord)))
        {
            foreach (var domain in remoteAttr.Domains)
            {
                if (!_proxyTypeDefs.ContainsKey(domain))
                    _proxyTypeDefs.Add(domain, new KeyList<TypeDefKind, KeyList<string, Type>>());

                if (!_proxyTypeDefs[domain].ContainsKey(TypeDefKind.Record))
                    _proxyTypeDefs[domain][TypeDefKind.Record] = new KeyList<string, Type>();

                _proxyTypeDefs[domain][TypeDefKind.Record][remoteAttr.FullName] = type;
            }
        }
        else if (Codec.InheritsClass(type, typeof(EpResource)))
        {
            foreach (var domain in remoteAttr.Domains)
            {

                if (!_proxyTypeDefs.ContainsKey(domain))
                    _proxyTypeDefs.Add(domain, new KeyList<TypeDefKind, KeyList<string, Type>>());

                if (!_proxyTypeDefs[domain].ContainsKey(TypeDefKind.Resource))
                    _proxyTypeDefs[domain][TypeDefKind.Resource] = new KeyList<string, Type>();

                _proxyTypeDefs[domain][TypeDefKind.Resource][remoteAttr.FullName] = type;
            }
        }
        else if (type.IsEnum)
        {
            foreach (var domain in remoteAttr.Domains)
            {
                if (!_proxyTypeDefs.ContainsKey(domain))
                    _proxyTypeDefs.Add(domain, new KeyList<TypeDefKind, KeyList<string, Type>>());

                if (!_proxyTypeDefs[domain].ContainsKey(TypeDefKind.Enum))
                    _proxyTypeDefs[domain][TypeDefKind.Enum] = new KeyList<string, Type>();

                _proxyTypeDefs[domain][TypeDefKind.Enum][remoteAttr.FullName] = type;
            }
        }
        else
        {
            throw new Exception("Proxy type must implement IResource or IRecord or be an enum.");
        }
    }

    /// <summary>
    /// Register TypeDef.
    /// </summary>
    /// <param name="typeDef">Resource type definition.</param>
    public uint RegisterLocalTypeDef(LocalTypeDef typeDef)
    {
        lock (_typeDefsLock)
        {
            //if (_localTypeDefs[typeDef.Kind].ContainsKey(typeDef.Id))
            if (_localTypeDefs.ContainsKey(typeDef.Id))
                throw new Exception($"TypeDef with same class Id already exists. {_localTypeDefs[typeDef.Id].Name} -> {typeDef.Name}");
            //throw new Exception($"TypeDef with same class Id already exists. {_localTypeDefs[typeDef.Kind][typeDef.Id].Name} -> {typeDef.Name}");

            var typeDefId = (uint)Interlocked.Increment(ref _typeDefsCounter);

            typeDef.Id = typeDefId;

            //_localTypeDefs[typeDef.Kind][typeDef.Id] = typeDef;
            _localTypeDefs[typeDef.Id] = typeDef;

            return typeDefId;
        }
    }

    public bool TryRegisterLocalTypeDef(LocalTypeDef typeDef)
    {
        lock (_typeDefsLock)
        {
            if (_localTypeDefs.ContainsKey(typeDef.Id))
                return false;

            var typeDefId = (uint)Interlocked.Increment(ref _typeDefsCounter);
            typeDef.Id = typeDefId;

            _localTypeDefs[typeDef.Id] = typeDef;

            return true;
        }
    }

    /// <summary>
    /// Registers a definition supplied by an <see cref="IDynamicResource"/>
    /// without replacing its stable identifier. Dynamic definitions are not
    /// backed by a CLR <see cref="LocalTypeDef"/>, so they cannot use the
    /// incremental local registration path, but remote peers must still be
    /// able to resolve them through TypeDefById.
    /// </summary>
    internal void RegisterDynamicTypeDef(TypeDef typeDef)
    {
        if (typeDef == null)
            throw new ArgumentNullException(nameof(typeDef));

        // The reserved range belongs to the well-known definitions (docs/tensor-quantized.md).
        if (WellKnownTypeDefs.IsWellKnown(typeDef.Id))
            throw WellKnownTypeDefs.ReservedIdError(typeDef.Id);

        if (WellKnownTypeDefs.GetByName(typeDef.Name) != null)
            throw WellKnownTypeDefs.ReservedNameError(typeDef.Name);

        lock (_typeDefsLock)
        {
            // A remote definition keeps the producer's id for wire lookups, but
            // TryRegisterRemoteTypeDef gives it a Warehouse-local id because remote
            // resource/record/enum id spaces can overlap. Dynamic proxy instances
            // must reuse that local registration instead of indexing by the wire id.
            var registrationId = typeDef is RemoteTypeDef remoteTypeDef
                && remoteTypeDef.LocalTypeDefId != 0
                    ? remoteTypeDef.LocalTypeDefId
                    : typeDef.Id;
            var existing = _localTypeDefs[registrationId];
            if (existing == null)
            {
                _localTypeDefs[registrationId] = typeDef;
                return;
            }

            if (ReferenceEquals(existing, typeDef) ||
                (existing.Kind == typeDef.Kind &&
                 existing.Version == typeDef.Version &&
                 string.Equals(existing.Name, typeDef.Name, StringComparison.Ordinal)))
            {
                return;
            }

            throw new InvalidOperationException(
                $"Dynamic TypeDef id {registrationId} is already registered by '{existing.Name}', not '{typeDef.Name}'.");
        }
    }

    internal KeyList<TypeDefKind, KeyList<string , Type>> GetProxyTypesByDomain(string domain)
    {
        return _proxyTypeDefs[domain];
    }

    static string NormalizeRemoteDomain(string domain)
        => string.IsNullOrWhiteSpace(domain) ? "anonymous" : domain;

    /// <summary>
    /// Definitions cached for a remote domain, in no particular order. They are only valid once
    /// the serving node has validated them (<c>SyncTypeDefs</c>); see docs/typedef-sync.md.
    /// </summary>
    internal List<RemoteTypeDef> GetCachedRemoteTypeDefs(string domain)
    {
        domain = NormalizeRemoteDomain(domain);
        lock (_typeDefsLock)
        {
            return _remoteTypeDefs.ContainsKey(domain)
                ? _remoteTypeDefs[domain].Values.ToList()
                : new List<RemoteTypeDef>();
        }
    }

    /// <summary>
    /// Applies the id changes a node reported for a domain's cached definitions. Removed
    /// definitions leave the cache (and are flagged); the others are re-keyed in two phases, so
    /// a permutation of ids cannot overwrite an entry that has not moved yet.
    /// </summary>
    internal List<RemoteTypeDef> ApplyRemoteTypeDefIdChanges(
        string domain,
        IReadOnlyCollection<ulong> removed,
        IReadOnlyCollection<(ulong OldId, ulong NewId)> moves)
    {
        domain = NormalizeRemoteDomain(domain);
        var removedDefinitions = new List<RemoteTypeDef>();

        lock (_typeDefsLock)
        {
            if (!_remoteTypeDefs.ContainsKey(domain))
                return removedDefinitions;

            var registry = _remoteTypeDefs[domain];

            foreach (var id in removed)
            {
                var definition = registry[id];
                if (definition == null)
                    continue;

                registry.Remove(id);
                definition.Removed = true;
                removedDefinitions.Add(definition);
            }

            var moving = new List<(RemoteTypeDef Definition, ulong NewId)>();
            foreach (var (oldId, newId) in moves)
            {
                var definition = registry[oldId];
                if (definition == null)
                    continue;

                moving.Add((definition, newId));
            }

            foreach (var (definition, _) in moving)
                registry.Remove(definition.Id);

            foreach (var (definition, newId) in moving)
            {
                definition.Id = newId;
                registry[newId] = definition;
            }
        }

        return removedDefinitions;
    }

    /// <summary>Forgets every cached definition of a domain (the node could not validate them).</summary>
    internal List<RemoteTypeDef> ClearRemoteTypeDefs(string domain)
    {
        domain = NormalizeRemoteDomain(domain);
        lock (_typeDefsLock)
        {
            if (!_remoteTypeDefs.ContainsKey(domain))
                return new List<RemoteTypeDef>();

            var all = _remoteTypeDefs[domain].Values.ToList();
            _remoteTypeDefs[domain].Clear();
            return all;
        }
    }

    // The definitions received from peers are kept for as long as the Warehouse is, so those a
    // peer can have it keep are counted. Under _typeDefsLock.
    int _remoteTypeDefCount;

    void CountRemoteTypeDef()
    {
        var limit = Configuration.Parser.MaximumRemoteTypeDefs;
        if (limit > 0 && _remoteTypeDefCount >= limit)
            throw new ParserLimitException(
                $"The Warehouse holds {limit} type definitions received from peers, which is the most it may hold.");
        _remoteTypeDefCount++;
    }

    public bool TryRegisterRemoteTypeDef(string domain, RemoteTypeDef typeDef)
    {
        domain = string.IsNullOrWhiteSpace(domain) ? "anonymous" : domain;
        lock (_typeDefsLock)
        {
            if (!_remoteTypeDefs.ContainsKey(domain))
            {
                _remoteTypeDefs.Add(domain, new KeyList<ulong, RemoteTypeDef>());
            }

            if (_remoteTypeDefs[domain].ContainsKey(typeDef.Id))
            {
                // Remote definitions are scoped by domain and survive an
                // EpConnection reconnect in the Warehouse cache. A freshly
                // parsed definition for that same remote id must inherit the
                // Warehouse-local id of the cached definition. Leaving it at
                // zero makes Instance.RegisterDynamicTypeDef fall back to the
                // producer's wire id, which can collide with an unrelated
                // local CLR definition.
                var existing = _remoteTypeDefs[domain][typeDef.Id];

                // The place belongs to the node the domain names (RemoteTypeDef.FromCaller).
                if (existing.FromCaller && !typeDef.FromCaller)
                    _remoteTypeDefs[domain][typeDef.Id] = typeDef;

                // Peers that dialled this node give the same domain and number their types each on
                // its own: another type under the id has a local id of its own, the same one each
                // time it is received.
                if (existing.Kind != typeDef.Kind || existing.Name != typeDef.Name
                    || ((existing.FromCaller || typeDef.FromCaller) && existing.Signature != typeDef.Signature))
                {
                    existing = _localTypeDefs.Values.OfType<RemoteTypeDef>().FirstOrDefault(x =>
                        x.Id == typeDef.Id && x.Kind == typeDef.Kind && x.Name == typeDef.Name
                        && x.Signature == typeDef.Signature
                        && (string.IsNullOrWhiteSpace(x.Domain) ? "anonymous" : x.Domain) == domain);

                    if (existing == null)
                    {
                        CountRemoteTypeDef();
                        typeDef.LocalTypeDefId = (uint)Interlocked.Increment(ref _typeDefsCounter);
                        _localTypeDefs[typeDef.LocalTypeDefId] = typeDef;
                        return false;
                    }
                }

                typeDef.LocalTypeDefId = existing.LocalTypeDefId;
                return false;
            }

            CountRemoteTypeDef();

            // @TODO: Try to find a proxy type for the remote type def, if not found, create a new proxy type and register it in the warehouse.
            _remoteTypeDefs[domain][typeDef.Id] = typeDef;

            var localTypeDefId = (uint)Interlocked.Increment(ref _typeDefsCounter);
            typeDef.LocalTypeDefId = localTypeDefId;
            _localTypeDefs[localTypeDefId] = typeDef;

            return true;
        }
    }


    //public TypeDef FindTypeDefByType(Type type)
    //{
    //    var remote = type.GetCustomAttribute<RemoteAttribute>();

    //    if (remote != null)
    //    {
    //        return GetRemoteTypeDefByName(remote.Domain, remote.FullName);
    //    }
    //    else
    //    {
    //        return GetLocalTypeDefByType(type);
    //    }
    //}

    //public TypeDef FindTypeDefByTypeDefId(TypeDefId typeDefId, string domain)
    //{
    //    if (typeDefId.Remote)
    //    {
    //        return GetRemoteTypeDefById(domain, typeDefId.Value);
    //    }
    //    else
    //    {
    //        return GetLocalTypeDefById(typeDefId.Value);
    //    }
    //}


    /// <summary>
    /// Get a TypeDef by type from the warehouse. If not in the warehouse, a new TypeDef is created and added to the warehouse.
    /// </summary>
    /// <param name="type">.Net type.</param>
    /// <returns>Resource TypeDef.</returns>
    public TypeDef GetLocalTypeDefByType(Type type)
    {
        //if (!(type.IsClass || type.IsEnum))
        //    return null;

        var baseType = ResourceProxy.GetBaseType(type);

        if (baseType == typeof(IResource)
            || baseType == typeof(IRecord))
            return null;

        // A well-known definition is built in, the same instance in every warehouse.
        var wellKnown = WellKnownTypeDefs.GetByType(baseType);
        if (wellKnown != null)
            return wellKnown;

        // Only resources, records and enums have type definitions; bail out for anything else.
        if (!Codec.ImplementsInterface(type, typeof(IResource))
            && !Codec.ImplementsInterface(type, typeof(IRecord))
            && !type.IsEnum)
            return null;

        lock (_typeDefsLock)
        {
            //var typeDef = _localTypeDefs.Values.FirstOrDefault(x => x is LocalTypeDef ltd 
            //                                                    && ltd.DefinedType == baseType);

            foreach (var td in _localTypeDefs.Values)
            {
                if (td is LocalTypeDef ltd && ltd.DefinedType == baseType)
                {
                    return td;
                }
                else if (td is RemoteTypeDef rtd && rtd.ProxyType == baseType)
                {
                    return td;
                }
            }

            //if (typeDef != null)
            //    return typeDef;

            // create new TypeDef for type

            //Console.WriteLine($"Creating {baseType.Name}");

            var ntd = new LocalTypeDef(baseType, this);
            //LocalTypeDef.GetDependencies(ntd, this);
            return ntd;
        }
    }

    /// <summary>
    /// Get a TypeDef by TypeId from the warehouse. If not in the warehouse, a new TypeDef is created and added to the warehouse.
    /// </summary>
    /// <param name="typeId">typeId.</param>
    /// <returns>TypeDef.</returns>
    public TypeDef GetLocalTypeDefById(ulong typeId)
    {
        // A well-known definition is built in; an id in the reserved range is never a warehouse's.
        if (WellKnownTypeDefs.IsWellKnown(typeId))
            return WellKnownTypeDefs.GetById(typeId);

        return _localTypeDefs[typeId];
    }


    public RemoteTypeDef GetRemoteTypeDefById(string domain, ulong typeId)
    {
        if (string.IsNullOrEmpty(domain) || !_remoteTypeDefs.ContainsKey(domain))
            return null;
        return _remoteTypeDefs[domain][typeId];

    }

    public TypeDef GetRemoteTypeDefByName(string domain, string typeName, TypeDefKind? typeDefKind = null)
    {
        if (!string.IsNullOrEmpty(domain) || !_remoteTypeDefs.ContainsKey(domain))
            return null;

        return _remoteTypeDefs[domain].Values.FirstOrDefault(x => x.Name == typeName);
    }

    public TypeDef FindProxyTypeDef(string typeName, string[] domains)
    {
        // @TODO: this might cause problems if there are multiple remote type defs with the same name in different domains, we should find a way to handle this case, maybe by adding the domain to the type name or by adding a namespace to the proxy types.
        foreach (var domain in domains)
        {
            if (!_remoteTypeDefs.ContainsKey(domain))
                continue;

            var typeDef = _remoteTypeDefs[domain].Values.FirstOrDefault(x => x.Name == typeName);
            if (typeDef != null)
                return typeDef;
        }

        return null;
    }

    //public TypeDef GetRemoteTypeDefByType(Type type)
    //{
    //    var remoteAttr = type.GetCustomAttribute<RemoteAttribute>();

    //    if (remoteAttr == null) return null;

    //    return GetRemoteTypeDefByName(remoteAttr.Domain, remoteAttr.FullName);
    //}

    /// <summary>
    /// Get a TypeDef by type name . If not in the warehouse, a new TypeDef is created and added to the warehouse.
    /// </summary>
    /// <param name="typeName">Class full name.</param>
    /// <returns>TypeDef.</returns>
    /// <summary>
    /// The definition this node serves under <paramref name="typeName"/>: a local or dynamic
    /// definition, never one held as a client of another node. Null when there is none.
    /// </summary>
    public TypeDef FindServedTypeDefByName(string typeName)
    {
        if (string.IsNullOrEmpty(typeName))
            return null;

        lock (_typeDefsLock)
        {
            foreach (var typeDef in _localTypeDefs.Values)
                if (typeDef is not RemoteTypeDef && typeDef.Name == typeName)
                    return typeDef;
        }

        return null;
    }

    public TypeDef GetLocalTypeDefByName(string typeName)
    {
        return _localTypeDefs.Values.FirstOrDefault(x => x.Name == typeName);
    }

    public bool Remove(IResource resource)
    {
        if (resource.Instance == null)
            return false;

        WeakReference<IResource> resourceReference;

        if (_resources.ContainsKey(resource.Instance.Id))
            _resources.TryRemove(resource.Instance.Id, out resourceReference);
        else
            return false;


        if (resource != resource.Instance.Store)
        {
            List<WeakReference<IResource>> list;
            if (_stores.TryGetValue(resource.Instance.Store, out list))
            {

                lock (((ICollection)list).SyncRoot)
                    list.Remove(resourceReference);

            }
        }
        if (resource is IStore)
        {
            var store = resource as IStore;

            List<WeakReference<IResource>> toBeRemoved;

            _stores.TryRemove(store, out toBeRemoved);


            foreach (var o in toBeRemoved)
            {
                IResource r;
                if (o.TryGetTarget(out r))
                    Remove(r);
            }

            StoreDisconnected?.Invoke(resource as IStore);
        }

        if (resource.Instance.Store != null)
            resource.Instance.Store.Remove(resource);

        resource.Destroy();

        resource.Instance = null;

        return true;
    }
}
