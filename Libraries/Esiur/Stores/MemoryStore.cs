using Esiur.Resource;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Esiur.Core;
using Esiur.Data;
using Esiur.Data.Types;
 
namespace Esiur.Stores;

public class MemoryStore : IStore, IResourceJournalStore
{
    public Instance Instance { get; set; }

    public event DestroyedEvent OnDestroy;


    KeyList<uint, IResource> resources = new KeyList<uint, IResource>();
    readonly IResourceJournalStore journal;

    public MemoryStore()
        : this(new ResourceJournalBuffer())
    {
    }

    public MemoryStore(IResourceJournalStore journal)
    {
        this.journal = journal ?? throw new ArgumentNullException(nameof(journal));
    }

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

    public void Destroy()
    {
        OnDestroy?.Invoke(this);
    }

    public string Link(IResource resource)
    {
        // A link starts with the store's name (IStore.Link), so Warehouse.Get resolves it.
        if (resource.Instance.Store == this)
            return this.Instance.Name + "/" + (string)resource.Instance.Variables["link"];

        return null;
    }

    // The path below this store a resource was put at, without the store's name.
    string RelativePath(IResource resource)
        => resource.Instance?.Store == this ? resource.Instance.Variables["link"] as string : null;

    public AsyncReply<IResource> Get(string path)
    {

        if (path.StartsWith("$"))
        {
            uint id;
            if (uint.TryParse(path.Substring(1), out id))
            {
                foreach (var r in resources)
                    if (r.Value.Instance.Id == id)
                        return new AsyncReply<IResource>(r.Value);
            }
        }
        else
        {
            foreach (var r in resources)
                if ((string)r.Value.Instance.Variables["link"] == path)
                    return new AsyncReply<IResource>(r.Value);
        }

        return new AsyncReply<IResource>(null);
    }

    public AsyncReply<bool> Put(IResource resource, string path)
    {

        resources.Add(resource.Instance.Id, resource);
        resource.Instance.Variables["children"] = new AutoList<IResource, Instance>(resource.Instance);
        resource.Instance.Variables["parents"] = new AutoList<IResource, Instance>(resource.Instance);
        resource.Instance.Variables["link"] = path;

        return new AsyncReply<bool>(true);
    }

    public AsyncReply<bool> Handle(ResourceOperation operation, IResourceContext context = null)
    { 
        return new AsyncReply<bool>(true);
    }

    public bool Record(IResource resource, string propertyName, object value, ulong? age, DateTime? dateTime)
    {
        throw new NotImplementedException();
    }

    public AsyncReply<KeyList<PropertyDef, PropertyValue[]>> GetRecord(IResource resource, DateTime fromDate, DateTime toDate)
    {
        throw new NotImplementedException();
    }


    public bool Modify(IResource resource, PropertyDef propertyDef, object value, ulong? age, DateTime? dateTime)
    {
        return true;
    }

    //public AsyncReply<bool> AddChild(IResource parent, IResource child)
    //{
    //    if (parent.Instance.Store == this)
    //    {
    //        (parent.Instance.Variables["children"] as AutoList<IResource, Instance>).Add(child);
    //        return new AsyncReply<bool>(true);
    //    }
    //    else
    //        return new AsyncReply<bool>(false);
    //}


    //public AsyncReply<bool> AddParent(IResource resource, IResource parent)
    //{

    //    if (resource.Instance.Store == this)
    //    {
    //        (resource.Instance.Variables["parents"] as AutoList<IResource, Instance>).Add(parent);
    //        return new AsyncReply<bool>(true);
    //    }
    //    else
    //        return new AsyncReply<bool>(false);
    //}

    public AsyncReply<bool> RemoveParent(IResource child, IResource parent)
    {
        throw new NotImplementedException();
    }

    public AsyncBag<T> Children<T>(IResource resource, string name) where T : IResource
    {
        var parentLink = ReferenceEquals(resource, this)
            ? string.Empty
            : (RelativePath(resource) ?? string.Empty).Trim('/');
        var prefix = parentLink.Length == 0 ? string.Empty : parentLink + "/";

        var children = resources
            .Where(entry => entry.Value is T)
            .Select(entry => new { Resource = (T)entry.Value, Link = RelativePath(entry.Value)?.Trim('/') })
            .Where(entry => entry.Link is not null && entry.Link.StartsWith(prefix, StringComparison.Ordinal))
            .Where(entry =>
            {
                var relative = entry.Link!.Substring(prefix.Length);
                return relative.Length > 0 && !relative.Contains('/');
            })
            .Where(entry => name is null || entry.Resource.Instance.Name == name)
            .Select(entry => entry.Resource)
            .ToArray();

        return new AsyncBag<T>(children);
 
        //var children = (resource.Instance.Variables["children"] as AutoList<IResource, Instance>);

        //if (name == null)
        //    return new AsyncBag<T>(children.Where(x => x is T).Select(x => (T)x).ToArray());
        //else
        //    return new AsyncBag<T>(children.Where(x => x is T && x.Instance.Name == name).Select(x => (T)x).ToArray());

    }

    public AsyncBag<T> Parents<T>(IResource resource, string name) where T : IResource
    {
        var parents = (resource.Instance.Variables["parents"] as AutoList<IResource, Instance>);

        if (name == null)
            return new AsyncBag<T>(parents.Where(x => x is T).Select(x => (T)x).ToArray());
        else
            return new AsyncBag<T>(parents.Where(x => x is T && x.Instance.Name == name).Select(x => (T)x).ToArray());
    }

    AsyncReply<bool> IStore.Remove(IResource resource)
    {
        resources.Remove(resource.Instance.Id);
        journal.RemoveJournal(resource);
        return AsyncReply.FromResult(true);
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
