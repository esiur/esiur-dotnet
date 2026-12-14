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

using Esiur.Data;
using Esiur.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Esiur.Security.Permissions;
using Esiur.Security.Authority;
using Esiur.Data.Types;

namespace Esiur.Resource;
public interface IStore : IResource
{
    AsyncReply<IResource> Get(string path); 
    AsyncReply<bool> Put(IResource resource, string path);
    /// <summary>
    /// The permanent link of a resource this store holds: a path that starts with this store's
    /// name (<c>{store}/...</c>) and that <see cref="Warehouse.Get{T}(string, IResourceContext)"/>
    /// resolves back to the resource. The warehouse passes <see cref="Get(string)"/> the part
    /// after the store's name. <see cref="Instance.Link"/> returns this value unchanged.
    /// </summary>
    string Link(IResource resource);
    //bool Record(IResource resource, string propertyName, object value, ulong? age, DateTime? dateTime);
    bool Modify(IResource resource, PropertyDef propertyDef, object value, ulong? age, DateTime? dateTime);
    AsyncReply<bool> Remove(IResource resource);

    AsyncReply<bool> Remove(string path);

    AsyncReply<bool> Move(IResource resource, string newPath);

    //bool RemoveAttributes(IResource resource, string[] attributes = null);

    //Structure GetAttributes(IResource resource, string[] attributes = null);

    //bool SetAttributes(IResource resource, Structure attributes, bool clearAttributes = false);



    //AsyncReply<bool> AddChild(IResource parent, IResource child);
    //AsyncReply<bool> RemoveChild(IResource parent, IResource child);

    //AsyncReply<bool> AddParent(IResource child, IResource parent);
    //AsyncReply<bool> RemoveParent(IResource child, IResource parent);


    AsyncBag<T> Children<T>(IResource resource, string name) where T : IResource;
    AsyncBag<T> Parents<T>(IResource resource, string name) where T : IResource;



    //AsyncReply<PropertyValue[]> GetPropertyRecord(IResource resource, string propertyName, ulong fromAge, ulong toAge);
    //AsyncReply<PropertyValue[]> GetPropertyRecordByDate(IResource resource, string propertyName, DateTime fromDate, DateTime toDate);

    //AsyncReply<KeyList<PropertyDef, PropertyValue[]>> GetRecord(IResource resource, ulong fromAge, ulong toAge);
    // AsyncReply<KeyList<PropertyDef, PropertyValue[]>> GetRecordByDate(IResource resource, DateTime fromDate, DateTime toDate);

    //AsyncReply<KeyList<PropertyDef, PropertyValue[]>> GetRecord(IResource resource, DateTime fromDate, DateTime toDate);
}
