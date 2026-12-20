using Esiur.Resource;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;

namespace Esiur.Data.Types;

#nullable enable

public class MemberData
{
    public MemberInfo Info;
    public string Name;
    public int Order;
    //public bool Inherited;
    public MemberData? Parent;
    public MemberData? Child;
    public ushort Index;

    public PropertyPermission PropertyPermission;

    //public ExportAttribute ExportAttribute;


    //public string Name => ExportAttribute?.Name ?? Info.Name;

    public MemberData(MemberInfo info, int order)
    {
        var exportAttr = info.GetCustomAttribute<ExportAttribute>();

        if (info is PropertyInfo pi)
        {
            if (exportAttr != null && exportAttr.Permission.HasValue)
            {
                if ((exportAttr.Permission == PropertyPermission.Write
                    || exportAttr.Permission == PropertyPermission.ReadWrite) && !pi.CanWrite)
                {
                    throw new Exception($"Property '{pi.Name}' does not have a setter, but ExportAttribute specifies it as writable.");
                }

                if ((exportAttr.Permission == PropertyPermission.Read
                    || exportAttr.Permission == PropertyPermission.ReadWrite) && !pi.CanRead)
                {
                    throw new Exception($"Property '{pi.Name}' does not have a getter, but ExportAttribute specifies it as readable.");
                }

                this.PropertyPermission = exportAttr.Permission.Value;
            }
            else
            {
                var writable = pi.CanWrite && !(IsResourceMember(pi) && HasRestrictedSetter(pi));

                this.PropertyPermission = (pi.CanRead && writable) ? PropertyPermission.ReadWrite 
                                                                   : writable ? PropertyPermission.Write 
                                                                              : PropertyPermission.Read;
            }
        }

        this.Name = exportAttr?.Name ?? info.Name;
        this.Info = info;
        this.Order = order;
    }

    // Only a resource has properties a peer can set. How a record is built is not its definition's business.
    static bool IsResourceMember(PropertyInfo pi)
        => pi.DeclaringType != null && typeof(IResource).IsAssignableFrom(pi.DeclaringType);

    /// <summary>
    /// Whether the author keeps the setter from code that can use the property: an accessor
    /// modifier (<c>private set</c>) or <c>init</c>. A property that is private as a whole and
    /// exported explicitly keeps nothing back, just like an exported private field.
    /// </summary>
    static bool HasRestrictedSetter(PropertyInfo pi)
    {
        var setter = pi.SetMethod;

        if (setter == null || setter.IsPublic)
            return setter != null && setter.ReturnParameter.GetRequiredCustomModifiers()
                .Any(x => x.FullName == "System.Runtime.CompilerServices.IsExternalInit");

        var getter = pi.GetMethod;
        var access = MethodAttributes.MemberAccessMask;

        return getter != null && (getter.Attributes & access) != (setter.Attributes & access);
    }

    /// <summary>
    /// The permission of the property a type exports: that of the member that first declares
    /// it, unless an override of it is declared read-only. An override that only leaves the
    /// setter out declares nothing.
    /// </summary>
    internal PropertyPermission GetPropertyPermission()
    {
        for (var md = Child; md != null; md = md.Child)
            if (md.Info.GetCustomAttribute<ReadOnlyAttribute>() != null
                || md.Info.GetCustomAttribute<ExportAttribute>()?.Permission == PropertyPermission.Read)
                return PropertyPermission.Read;

        return PropertyPermission;
    }

    public MemberInfo GetMemberInfo()
    {
        var rt = Info;
        var md = Child;
        while (md != null)
        {
            rt = Info;
            md = md.Child;
        }
        return rt;
    }

    //public string? GetAnnotation()
    //{
    //    string? rt = null;
    //    var md = this;
    //    while (md != null)
    //    {
    //        var annotationAttr = md.Info.GetCustomAttribute<AnnotationAttribute>();
    //        if (annotationAttr != null)
    //            rt = annotationAttr.Annotation;
    //        md = md.Child;
    //    }

    //    return rt;
    //}
}

