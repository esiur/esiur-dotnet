/*
 
Copyright (c) 2020 Ahmed Kh. Zamil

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
using Esiur.Resource;
using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using Esiur.Proxy;
using System.Linq;
using Microsoft.EntityFrameworkCore.Metadata;
using System.Reflection;
using Esiur.Security.Authority;
using System.Collections;
using Esiur.Data.Types;

namespace Esiur.Stores.EntityCore;
public class EntityStore : IStore, IResourceJournalStore
{
    public Instance Instance { get; set; }

    bool initialized = false;


    public bool Initialized => initialized;

    public event DestroyedEvent OnDestroy;

    Dictionary<Type, Dictionary<object, WeakReference>> DB = new Dictionary<Type, Dictionary<object, WeakReference>>();
    object DBLock = new object();
    readonly ResourceJournalBuffer journal = new();

    public ResourceCursor OpenJournal(
        IResource resource,
        string resourceKey,
        ResourceCursor proposedCursor) =>
        journal.OpenJournal(resource, resourceKey, proposedCursor);

    public bool AppendJournalEntry(IResource resource, ResourceJournalEntry entry, bool retain) =>
        journal.AppendJournalEntry(resource, entry, retain);

    public ResourceJournalPage QueryJournal(IResource resource, ResourceJournalQuery query) =>
        journal.QueryJournal(resource, query);

    public void RemoveJournal(IResource resource) => journal.RemoveJournal(resource);

    Dictionary<string, EntityTypeInfo> TypesByName = new Dictionary<string, EntityTypeInfo>();
    internal Dictionary<Type, EntityTypeInfo> TypesByType = new Dictionary<Type, EntityTypeInfo>();

    //[Attribute]
    public Func<DbContext> Getter { get; set; }


    public AsyncReply<IResource> Get(string path)
    {
        var p = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (p.Length != 2 || !TypesByName.TryGetValue(p[0], out var ti))
            return new AsyncReply<IResource>(null);

        object id;
        try
        {
            id = Convert.ChangeType(p[1], ti.PrimaryKey.PropertyType);
        }
        catch (Exception) when (
            ti.PrimaryKey.PropertyType != typeof(string))
        {
            return new AsyncReply<IResource>(null);
        }

        // Get db
        using (var db = Getter())
        {

            var res = db.Find(ti.Type.ClrType, id) as IResource;


            if (res == null)
            {
                return new AsyncReply<IResource>(null);

                //var rt = new AsyncReply<IResource>();
                //rt.TriggerError(new AsyncException(ErrorType.Management,
                //    (ushort)ExceptionCode.ResourceNotFound, "Resource not found."));
                //return rt;
            }


            // load navigation properties
            var ent = db.Entry(res);

            foreach (var rf in ent.References)
            {
                rf.Load();
            }

            foreach(var col in ent.Collections)
            {
                col.Load();               
            }

            //var refs = ent.References.ToList();

            return new AsyncReply<IResource>(res);
        }
    }

    public AsyncReply<bool> Put(IResource resource, string path)
    {
        if (resource == this)
            return new AsyncReply<bool>(true);

        // A well-known record has no stored form in this version (docs/tensor-quantized.md,
        // "Properties, regions, the journal and storage"): refused before anything is kept.
        foreach (var pt in resource.Instance.Definition.Properties)
            if (pt.ValueType is TruTypeDef { TypeDef: var valueTypeDef } && WellKnownTypeDefs.IsWellKnown(valueTypeDef))
                throw new NotSupportedException($"Property `{pt.Name}` of type {valueTypeDef.Name} has no stored form.");

        var type = ResourceProxy.GetBaseType(resource);


        var eid = TypesByType[type].PrimaryKey.GetValue(resource);

        lock (DBLock)
        {
            if (DB[type].ContainsKey(eid))
                DB[type].Remove(eid);

            DB[type].Add(eid, new WeakReference(resource));
        }

        return new AsyncReply<bool>(true);
    }

    public IResource GetById(Type type, object id)
    {
        if (!initialized)
            throw new Exception("Store is not initialized. Make sure the Warehouse is open.");

        lock (DBLock)
        {
            if (!DB[type].ContainsKey(id))
                return null;

            if (!DB[type][id].IsAlive)
                return null;

            return DB[type][id].Target as IResource;
        }
    }



    //public T CreateDB()
    //{

    //}

    //DbContext dbContext;
    //[Attribute]
    //public DbContext DbContext { get; set; }

    public string Link(IResource resource)
    {
        var type = ResourceProxy.GetBaseType(resource.GetType());

        var id = TypesByType[type].PrimaryKey.GetValue(resource);
        //DbContext.Model.FindEntityType(type).DisplayName();


        //            DbContext.Model.FindEntityType(type).DisplayName
        //var entityType = DbContext.Model.FindEntityType(type);
        //var id = entityType.FindPrimaryKey().Properties
        //            .FirstOrDefault()?.PropertyInfo
        //            .GetValue(resource);
        //        var id = Types

        if (id != null)
            return this.Instance.Name + "/" + type.Name + "/" + id.ToString();
        else
            return this.Instance.Name + "/" + type.Name;
    }

    public bool Record(IResource resource, string propertyName, object value, ulong? age, DateTime? dateTime)
    {
        return true;
        //throw new NotImplementedException();
    }

    public bool Modify(IResource resource, PropertyDef propertyDef, object value, ulong? age, DateTime? dateTime)
    {
        return true;
        //throw new NotImplementedException();
    }

 
    public AsyncReply<bool> AddChild(IResource parent, IResource child)
    {
        throw new NotImplementedException();
    }

    public AsyncReply<bool> RemoveChild(IResource parent, IResource child)
    {
        throw new NotImplementedException();
    }

    public AsyncReply<bool> AddParent(IResource child, IResource parent)
    {
        throw new NotImplementedException();
    }

    public AsyncReply<bool> RemoveParent(IResource child, IResource parent)
    {
        throw new NotImplementedException();
    }

    public AsyncBag<T> Children<T>(IResource resource, string name) where T : IResource
    {
        return new AsyncBag<T>(null);
    }

    public AsyncBag<T> Parents<T>(IResource resource, string name) where T : IResource
    {
        throw new NotImplementedException();
    }

    public AsyncReply<KeyList<PropertyDef, PropertyValue[]>> GetRecord(IResource resource, DateTime fromDate, DateTime toDate)
    {
        throw new NotImplementedException();
    }

    internal DbContextOptions Options { get; set; }

    public AsyncReply<bool> Handle(ResourceOperation operation, IResourceContext context = null)
    {
        if (operation == ResourceOperation.Initialize)// SystemInitialized && DbContext != null)
        {

            if (Getter == null)
                throw new InvalidOperationException(
                    $"EntityStore `{Instance?.Name}` has no DbContext getter. Set "
                    + "EntityStore.Getter, pass one to UseEsiur(store, getter), or register the store "
                    + "with services.AddEntityStore<TContext>(...).");
            //  DbContextProvider = () => Activator.CreateInstance(Options.Options.ContextType, Options.Options) as DbContext;


            ReloadModel();

            initialized = true;
        }

        return new AsyncReply<bool>(true);
    }

    public void ReloadModel()
    {

        TypesByName.Clear();
        TypesByType.Clear();

        using var context = Getter();

        var types = context.Model.GetEntityTypes();
        foreach (var t in types)
        {
            var ti = new EntityTypeInfo()
            {
                Name = t.ClrType.Name,
                PrimaryKey = t.FindPrimaryKey().Properties.FirstOrDefault()?.PropertyInfo,
                Type = t,
                //Getter = getter
            };

            TypesByName.Add(t.ClrType.Name, ti);
            TypesByType.Add(t.ClrType, ti);

            if (!DB.ContainsKey(t.ClrType))
                DB.Add(t.ClrType, new Dictionary<object, WeakReference>());
        }
    }

    public void Destroy()
    {
        OnDestroy?.Invoke(this);
    }

    public AsyncReply<bool> Remove(IResource resource)
    {
        var type = ResourceProxy.GetBaseType(resource);

        var eid = TypesByType[type].PrimaryKey.GetValue(resource);

        lock (DBLock)
        {
            if (DB[type].ContainsKey(eid))
            {
                DB[type].Remove(eid);
                journal.RemoveJournal(resource);
                return new AsyncReply<bool>(true);
            }
        }

        return new AsyncReply<bool>(false);
    }

    public AsyncReply<bool> Remove(string path)
    {
        throw new NotImplementedException();
    }

    public AsyncReply<bool> Move(IResource resource, string newPath)
    {
        throw new NotImplementedException();
    }
}
