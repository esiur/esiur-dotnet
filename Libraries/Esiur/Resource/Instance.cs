using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Esiur.Data;
using System.Runtime.CompilerServices;
using System.Reflection;
using Esiur.Misc;
using Esiur.Security.Permissions;
using Esiur.Security.Management;
using Esiur.Security.Authority;
using Esiur.Proxy;
using Esiur.Core;
using System.Text.Json;
using System.ComponentModel.DataAnnotations.Schema;
using System.Reflection.Emit;
using Esiur.Data.Types;
using Esiur.Protocol;

namespace Esiur.Resource;

[NotMapped]
public class Instance
{
	string name;

	// public int IntVal { get; set; }


	WeakReference<IResource> resource;
	IStore store;
	TypeDef definition;
	AutoList<IResourceManager, Instance> managers;


	public event PropertyModifiedEvent PropertyModified;



	public event EventOccurredEvent EventOccurred;
	public event CustomEventOccurredEvent CustomEventOccurred;
	public event ResourceDestroyedEvent Destroyed;

	bool loading = false;

	//KeyList<string, object> attributes;

	List<ulong?> ages = new();
	List<DateTime?> modificationDates = new();

	// Where each tensor property changed since its last whole-value modification
	// (docs/tensor-reattach.md). Nothing is kept for a property that never had a region update.
	Dictionary<ushort, RegionLog> regionLogs;

	/// <summary>
	/// Boxes kept per tensor property for reattach deltas; 0 keeps none, and every reattach of
	/// a modified tensor then transfers it whole.
	/// </summary>
	public int MaximumRegionLogEntries { get; set; } = 64;

	private ulong instanceAge;
	private Guid streamGeneration;
	private readonly object journalSync = new();
	private byte hops;
	private DateTime instanceModificationDate;

	uint id;

	public KeyList<string, object> Variables { get; } = new KeyList<string, object>();

	/// <summary>
	/// Instance attributes are custom properties associated with the instance, a place to store information by IStore.
	/// </summary>
	//public KeyList<string, object> Attributes
	//{
	//    get
	//    {
	//        return attributes;
	//    }
	//}

	public override string ToString()
	{
		return name + " (" + Link + ")";
	}

	public bool RemoveAttributes(string[] attributes = null)
	{

		return false;

		/*
        IResource res;

        if (!resource.TryGetTarget(out res))
            return false;

        return store.RemoveAttributes(res, attributes);
        */

		/*
        if (attributes == null)
            this.attributes.Clear();
        else
        {
            foreach (var attr in attributes)
                this.attributes.Remove(attr);
        }

        return true;
        */
	}

	public Map<string, object> GetAttributes(string[] attributes = null)
	{
		// @TODO
		var rt = new Map<string, object>();

		if (attributes != null)
		{
			for (var i = 0; i < attributes.Length; i++)
			{
				var at = definition.GetAttributeDef(attributes[i]);
				if (at != null)
				{

				}
			}
		}

		return rt;
	}

	public bool SetAttributes(Map<string, object> attributes, bool clearAttributes = false)
	{

		// @ TODO
		IResource res;

		if (resource.TryGetTarget(out res))
		{
			foreach (var kv in attributes)
			{
				var at = definition.GetAttributeDef(kv.Key);

				if (at != null)
					if (at.PropertyInfo.CanWrite)
						at.PropertyInfo.SetValue(res, RuntimeCaster.Cast(kv.Value, at.PropertyInfo.PropertyType));

			}
		}

		return true;


		/*
        try
        {

            if (clearAttributes)
                this.attributes.Clear();

            foreach (var attr in attributes)
                if (attr.Key == "name")
                    this.name = attr.Value as string;
                else if (attr.Key == "managers")
                {
                    this.managers.Clear();

                    var mngrs = attr.Value as object[];

                    foreach (var mngr in mngrs)
                    {
                        var m = mngr as Structure;
                        var type = Type.GetType(m["type"] as string);
                        if (Codec.ImplementsInterface(type, typeof(IPermissionsManager)))
                        {
                            var settings = m["settings"] as Structure;
                            var manager = Activator.CreateInstance(type) as IPermissionsManager;

                            IResource res;
                            if (this.resource.TryGetTarget(out res))
                            {
                                manager.Initialize(settings, res);
                                this.managers.Add(manager);
                            }
                        }
                        else
                            return false;
                    }
                }
                else
                {
                    this.attributes[attr.Key] = attr.Value;
                }

        }
        catch
        {
            return false;
        }

        return true;
        */
	}

	/*
    public Structure GetAttributes()
    {
        var st = new Structure();
        foreach (var a in attributes.Keys)
            st[a] = attributes[a];

        st["name"] = name;

        var mngrs = new List<Structure>();

        foreach (var manager in managers)
        {
            var mngr = new Structure();
            mngr["settings"] = manager.Settings;
            mngr["type"] = manager.GetType().FullName;
            mngrs.Add(mngr);
        }

        st["managers"] = mngrs;

        return st;
    }*/

	/// <summary>
	/// Re-keys the per-property ages and modification dates after the definition changed in
	/// place: values follow their property by name, new properties start empty.
	/// </summary>
	internal void RemapProperties(TypeDef current, TypeDefLayout previous)
	{
		var oldAges = ages;
		var oldDates = modificationDates;
		var newAges = new List<ulong?>();
		var newDates = new List<DateTime?>();

		for (var i = 0; i < current.Properties.Length; i++)
		{
			newAges.Add(0);
			newDates.Add(DateTime.MinValue);
		}

		foreach (var property in current.Properties)
		{
			if (!previous.Properties.TryGetValue(property.Name, out var oldIndex))
				continue;

			if (oldIndex < oldAges.Count)
				newAges[property.Index] = oldAges[oldIndex];
			if (oldIndex < oldDates.Count)
				newDates[property.Index] = oldDates[oldIndex];
		}

		ages = newAges;
		modificationDates = newDates;

		// The logs are keyed by the old indexes; without them a reattach sends whole values.
		lock (journalSync)
			regionLogs = null;
	}

	/// <summary>The change log of a property, or null when it has none. For diagnostics and tests.</summary>
	public RegionLog GetRegionLog(ushort index)
	{
		lock (journalSync)
			return regionLogs != null && regionLogs.TryGetValue(index, out var log) ? log : null;
	}

	// Both run inside the journal lock.
	void LogRegion(ushort index, ulong baseAge, ulong revision, int[] offset, int[] size)
	{
		if (MaximumRegionLogEntries <= 0)
		{
			regionLogs?.Remove(index);
			return;
		}

		regionLogs ??= new Dictionary<ushort, RegionLog>();

		if (!regionLogs.TryGetValue(index, out var log))
			regionLogs.Add(index, log = new RegionLog(baseAge));

		log.Add(revision, offset, size, MaximumRegionLogEntries);
	}

	void ClearRegionLog(ushort index) => regionLogs?.Remove(index);

	/// <summary>
	/// Forgets the change log of a property whose value was replaced without a modification
	/// being raised, as a reattach does: the log no longer leads to the value held.
	/// </summary>
	internal void ForgetRegionLog(ushort index)
	{
		lock (journalSync)
			ClearRegionLog(index);
	}

	/// <summary>
	/// Get the age of a given property index.
	/// </summary>
	/// <param name="index">Zero-based property index.</param>
	/// <returns>Age.</returns>
	public ulong? GetAge(ushort index)
	{
		if (index < ages.Count)
			return ages[index];
		else
			return 0;
	}

	/// <summary>
	/// Set the age of a property.
	/// </summary>
	/// <param name="index">Zero-based property index.</param>
	/// <param name="value">Age.</param>
	public void SetAge(ushort index, ulong? value)
	{
		if (index < ages.Count)
		{
			ages[index] = value;
			if (value > instanceAge)
				instanceAge = (ulong)value;
		}
	}

	/// <summary>
	/// Set the modification date of a property.
	/// </summary>
	/// <param name="index">Zero-based property index.</param>
	/// <param name="value">Modification date.</param>
	public void SetModificationDate(ushort index, DateTime? value)
	{
		if (index < modificationDates.Count)
		{
			modificationDates[index] = value;
			if (value > instanceModificationDate)
				instanceModificationDate = (DateTime)value;
		}
	}

	/// <summary>
	/// Get modification date of a specific property.
	/// </summary>
	/// <param name="index">Zero-based property index</param>
	/// <returns>Modification date.</returns>
	public DateTime? GetModificationDate(ushort index)
	{
		if (index < modificationDates.Count)
			return modificationDates[index];
		else
			return DateTime.MinValue;
	}


	/// <summary>
	/// Load property value (used by stores)
	/// </summary>
	/// <param name="name">Property name</param>
	/// <param name="age">Property age</param>
	/// <param name="value">Property value</param>
	/// <returns></returns>
	public bool LoadProperty(string name, ulong? age, DateTime? modificationDate, object value)
	{

		IResource res;

		if (!resource.TryGetTarget(out res))
			return false;

		var pt = definition.GetPropertyDefByName(name);

		if (pt == null)
			return false;

		/*
#if NETSTANDARD
        var pi = resource.GetType().GetTypeInfo().GetProperty(name, new[] { resource.GetType() });
#else
        var pi = resource.GetType().GetProperty(pt.Name);
#endif
*/

		if (pt.PropertyInfo.PropertyType.IsGenericType
			&& pt.PropertyInfo.PropertyType.GetGenericTypeDefinition() == typeof(PropertyContext<>))
			return false;


		if (pt.PropertyInfo.CanWrite)
		{
			try
			{
				loading = true;

				pt.PropertyInfo.SetValue(res, RuntimeCaster.Cast(value, pt.PropertyInfo.PropertyType));
			}
			catch (Exception ex)
			{
				//Console.WriteLine(resource.ToString() + " " + name);
				Global.Log(ex);
			}

			loading = false;
		}


		SetAge(pt.Index, age);
		SetModificationDate(pt.Index, modificationDate);

		return true;
	}

	/// <summary>
	/// Legacy alias for the resource-wide revision. It advances for every
	/// property modification and event occurrence.
	/// </summary>
	public ulong Age
	{
		get { lock (journalSync) return instanceAge; }
		internal set { lock (journalSync) instanceAge = value; }
	}

	/// <summary>
	/// Current resource revision. Unlike the legacy property-only age, this
	/// advances for every property modification and event occurrence.
	/// </summary>
	public ulong Revision
	{
		get { lock (journalSync) return instanceAge; }
	}

	/// <summary>Generation of the current resource change stream.</summary>
	public Guid Generation
	{
		get { lock (journalSync) return streamGeneration; }
	}

	/// <summary>Current replay cursor for the resource.</summary>
	public ResourceCursor Cursor
	{
		get { lock (journalSync) return new ResourceCursor(streamGeneration, instanceAge); }
	}

	/// <summary>
	/// Number of nodes to reach the original resource.
	/// </summary>
	public byte Hops
	{
		get { return hops; }
		internal set { hops = value; }
	}


	/// <summary>
	/// Last modification date.
	/// </summary>
	public DateTime? ModificationDate
	{
		get
		{
			return instanceModificationDate;
		}
	}

	/// <summary>
	/// Instance Id.
	/// </summary>
	public uint Id
	{
		get { return id; }
	}

	/// <summary>
	/// Import properties from bytes array.
	/// </summary>
	/// <param name="properties"></param>
	/// <returns></returns>
	public bool Deserialize(PropertyValue[] properties)
	{
		for (var i = 0; i < properties.Length; i++)
		{
			var pt = this.definition.GetPropertyDefByIndex((ushort)i);
			if (pt != null)
			{
				var pv = properties[i];
				LoadProperty(pt.Name, pv.Age, pv.Date, pv.Value);
			}
		}

		return true;
	}

	public string ToJson()
	{
		IResource res;
		if (resource.TryGetTarget(out res))
			return JsonSerializer.Serialize(res, Global.SerializeOptions);
		else
			return null;
	}

	/// <summary>
	/// Export all properties with ResourceProperty attributed as bytes array.
	/// </summary>
	/// <returns></returns>
	public PropertyValue[] Serialize() => Serialize(null);

	/// <summary>
	/// Exports every property in member order, as <see cref="Serialize()"/>, except that a
	/// property <paramref name="readable"/> refuses is not read: it is exported as
	/// <see cref="Hidden"/> (a null value of age 0 with no date), so that the positions of the
	/// others do not change.
	/// </summary>
	internal PropertyValue[] Serialize(Func<PropertyDef, bool> readable)
	{
		IResource res;

		if (!resource.TryGetTarget(out res))
			throw new Exception("Resource no longer available.");


		if (res is IDynamicResource dynamicResource)
		{
			var values = dynamicResource.SerializeResource();

			if (readable != null)
				foreach (var pt in definition.Properties)
					if (pt.Index < values.Length && !readable(pt))
						values[pt.Index] = Hidden();

			return values;
		}

		var props = new List<PropertyValue>();

		foreach (var pt in definition.Properties)
		{
			if (readable != null && !readable(pt))
			{
				props.Add(Hidden());
				continue;
			}

			var rt = ReadProperty(pt, res);
			props.Add(new PropertyValue(rt, ages[pt.Index], modificationDates[pt.Index]));
		}

		return props.ToArray();
	}

	/// <summary>What a property the reader may not read is exported as.</summary>
	internal static PropertyValue Hidden() => new PropertyValue(null, 0UL, null);

	/// <summary>
	/// Export all properties with ResourceProperty attributed as bytes array after a specific age.
	/// </summary>
	/// <returns></returns>
	public Map<ushort, PropertyValue> SerializeAfter(ulong age = 0)
		=> SerializeAfter(age, null);

	/// <summary>
	/// Exports the properties modified after an age, and those in <paramref name="always"/>
	/// whatever their age.
	/// </summary>
	internal Map<ushort, PropertyValue> SerializeAfter(ulong age, ICollection<ushort> always,
		Func<PropertyDef, bool> readable = null)
	{
		IResource res;

		if (!resource.TryGetTarget(out res))
			throw new Exception("Resource no longer available.");

		if (res is IDynamicResource dynamicResource)
		{
			var after = dynamicResource.SerializeResourceAfter(age);

			if (readable != null)
				foreach (var pt in definition.Properties)
					if (!readable(pt))
						after.Remove(pt.Index);

			if (always != null)
				foreach (var index in always)
					if (!after.ContainsKey(index) && index < ages.Count)
						after.Add(index, new PropertyValue(
							dynamicResource.GetResourceProperty(index), ages[index], modificationDates[index]));

			return after;
		}

		var props = new Map<ushort, PropertyValue>();

		foreach (var pt in definition.Properties)
		{
			if (readable != null && !readable(pt))
				continue;

			if (res.Instance.GetAge(pt.Index) > age || (always != null && always.Contains(pt.Index)))
			{
				var rt = ReadProperty(pt, res);
				props.Add(pt.Index,
					new PropertyValue(rt,
					ages[pt.Index],
					modificationDates[pt.Index]));
			}
		}

		return props;
	}

	// A getter that throws is reported with the property it belongs to.
	object ReadProperty(PropertyDef property, IResource res)
	{
		try
		{
			return property.PropertyInfo.GetValue(res, null);
		}
		catch (Exception ex)
		{
			throw new PropertyReadException(property.Name, Link,
				ex is System.Reflection.TargetInvocationException { InnerException: { } inner } ? inner : ex);
		}
	}

	/// <summary>Exports every property keyed by its member index.</summary>
	public Map<ushort, PropertyValue> SerializeMap() => SerializeMap(null);

	/// <summary>
	/// Exports every property keyed by its member index, leaving out those
	/// <paramref name="readable"/> refuses, which are not read.
	/// </summary>
	internal Map<ushort, PropertyValue> SerializeMap(Func<PropertyDef, bool> readable)
	{
		var values = Serialize(readable);
		var map = new Map<ushort, PropertyValue>();
		for (var index = 0; index < values.Length; index++)
		{
			var pt = definition.GetPropertyDefByIndex((ushort)index);
			if (readable != null && pt != null && !readable(pt))
				continue;
			map.Add((ushort)index, values[index]);
		}
		return map;
	}


	/// <summary>
	/// If True, the instance can be stored to disk.
	/// </summary>
	/// <returns></returns>
	public bool IsStorable()
	{
#if NETSTANDARD
		var attrs = resource.GetType().GetTypeInfo().GetCustomAttributes(typeof(Storable), true).ToArray();
#else
            var attrs = resource.GetType().GetCustomAttributes(typeof(Storable), true);
#endif
		return attrs.Length > 0;

	}


	internal void EmitModification(PropertyDef pt, object value)
	{
		// A tensor that its declaration does not accept is refused before it is stored,
		// journaled or sent (docs/tensor-type.md, "Shape validation").
		var mismatch = TruTensor.DescribeMismatch(pt.ValueType, value);
		if (mismatch != null)
			throw new ArgumentException($"Property `{pt.Name}` {mismatch}");

		// A QuantizedTensor that breaks a rule of its own is refused the same way, whatever the
		// property declares (docs/tensor-quantized.md, "Validation").
		QuantizedTensor.Refuse(value);

		IResource res;
		if (this.resource.TryGetTarget(out res))
		{
			lock (journalSync)
			{
				var cursor = NextCursor();
				var now = DateTime.UtcNow;

				ages[pt.Index] = cursor.Revision;
				modificationDates[pt.Index] = now;
				instanceModificationDate = now;
				ClearRegionLog(pt.Index);

				store.Modify(res, pt, value, cursor.Revision, now);
				CommitJournal(res, new ResourceJournalEntry(
					cursor,
					now,
					ResourceJournalEntryKind.PropertyModified,
					pt.Index,
					value), pt.Historical);

				PropertyModified?.Invoke(new PropertyModificationInfo(res, pt, value, cursor, now));
			}
		}
	}

	/// <summary>
	/// Publishes a change to part of a tensor property that was made in place
	/// (docs/tensor-type.md, "Region updates"). The region is copied out of the tensor once,
	/// here, and that copy is what the attached connections receive.
	/// </summary>
	internal void EmitRegionModification(PropertyDef pt, object value, int[] offset, int[] size)
	{
		var mismatch = TruTensor.DescribeMismatch(pt.ValueType, value);
		if (mismatch != null)
			throw new ArgumentException($"Property `{pt.Name}` {mismatch}");

		var tensor = value as Tensor ?? (value as RaggedTensor)?.Values;
		var array = tensor == null && value != null && Tensor.IsRectangularArrayType(value.GetType())
			? (Array)value
			: null;

		if (tensor == null && array == null)
			throw new ArgumentException($"Property `{pt.Name}` holds no tensor to take a region of.");

		var shape = tensor != null ? tensor.ShapeArray : ShapeOf(array);

		if (!TensorRegion.Fits(shape, offset, size))
			throw new ArgumentException(
				$"Property `{pt.Name}` is {DescribeTensor(value, tensor, array)} " +
				$"and {TensorRegion.DescribeMissing(offset, size)}.");

		IResource res;
		if (this.resource.TryGetTarget(out res))
		{
			lock (journalSync)
			{
				// Copied inside the lock, so that two region updates of the same elements are
				// applied by a receiver in the order their contents were read.
				var region = new TensorRegion(
					offset,
					tensor != null ? tensor.CopyRegion(offset, size) : Tensor.CopyRegionOf(array, offset, size));

				CommitRegion(res, pt, value, region);
			}
		}
	}

	// The tail of a region modification, inside the journal lock: the next revision, the change
	// log, the store, the journal and the notification. The region is already separate from
	// the tensor.
	ulong CommitRegion(IResource res, PropertyDef pt, object value, TensorRegion region)
	{
		// The revision this region builds on. A receiver whose copy is at another
		// revision has missed something and asks for the whole value.
		var baseAge = ages[pt.Index] ?? 0;

		var cursor = NextCursor();
		var now = DateTime.UtcNow;

		ages[pt.Index] = cursor.Revision;
		modificationDates[pt.Index] = now;
		instanceModificationDate = now;
		LogRegion(pt.Index, baseAge, cursor.Revision, region.OffsetArray, region.Value.ShapeArray);

		// A store that can use the region is given it; any other writes the whole value.
		if (store is IRegionStore regions)
			regions.ModifyRegion(res, pt, region, value, cursor.Revision, now);
		else
			store.Modify(res, pt, value, cursor.Revision, now);

		// The journal keeps the region. The whole value goes with it for a journal that
		// holds nothing the region applies to, and is valid only during the call.
		CommitJournal(res, new ResourceJournalEntry(
			cursor,
			now,
			ResourceJournalEntryKind.PropertyRegionModified,
			pt.Index,
			region,
			value), pt.Historical);

		PropertyModified?.Invoke(new PropertyModificationInfo(res, pt, value, cursor, now, region, baseAge));

		return cursor.Revision;
	}

	// A region of a ragged value is one of its values tensor, and is described with it:
	// `Ragged<Int32>[2,~] with values Tensor<Int32>[4]` (docs/tensor-ragged.md, "Region requests").
	static string DescribeTensor(object value, Tensor tensor, Array array)
		=> value is RaggedTensor ragged
			? ragged.DescribeWithValues()
			: tensor != null
			? tensor.ToString()
			: $"Tensor<{Tensor.GetElementIdentifier(array.GetType().GetElementType())}>{Tensor.FormatShape(ShapeOf(array))}";

	/// <summary>
	/// Applies a region write of a client (docs/tensor-region-writes.md): the checks, the
	/// resource's own say, the elements and the modification are one unit under the journal
	/// lock. Returns the revision the write was given.
	/// </summary>
	internal ulong WriteRegion(PropertyDef pt, int[] offset, Tensor elements, ulong? baseAge, EpConnection sender)
	{
		if (!resource.TryGetTarget(out var res))
			throw new Exception("Resource no longer available.");

		lock (journalSync)
		{
			if (!pt.RegionWritable)
				throw new InvalidOperationException($"Property `{pt.Name}` does not accept region writes.");

			TryGetPropertyValue(pt.Name, out var value);

			var tensor = value as Tensor ?? (value as RaggedTensor)?.Values;
			var array = tensor == null && value != null && Tensor.IsRectangularArrayType(value.GetType())
				? (Array)value
				: null;

			if (tensor == null && array == null)
				throw new ArgumentException($"Property `{pt.Name}` holds no tensor to take a region of.");

			var elementType = tensor != null
				? tensor.ElementType
				: Tensor.GetElementIdentifier(array.GetType().GetElementType());

			if (elementType != elements.ElementType)
				throw new ArgumentException(
					$"Property `{pt.Name}` is {DescribeTensor(value, tensor, array)} and cannot take a region of Tensor<{elements.ElementType}>.");

			var shape = tensor != null ? tensor.ShapeArray : ShapeOf(array);

			if (!TensorRegion.Fits(shape, offset, elements.ShapeArray))
				throw new ArgumentException(
					$"Property `{pt.Name}` is {DescribeTensor(value, tensor, array)} " +
					$"and {TensorRegion.DescribeMissing(offset, elements.ShapeArray)}.");

			var current = ages[pt.Index] ?? 0;

			if (baseAge.HasValue && baseAge.Value != current)
				throw new AsyncException(ErrorType.Exception, (ushort)ExceptionCode.RevisionConflict,
					$"Property `{pt.Name}` is at revision {current} and the write builds on revision {baseAge.Value}.");

			var region = new TensorRegion(offset, elements);

			// The resource sees the write before anything has changed.
			(res as IRegionWriteHandler)?.RegionWriting(pt, region, sender);

			if (tensor != null)
				tensor.AssignRegion(region);
			else
				AssignRegionTo(array, region);

			return CommitRegion(res, pt, value, region);
		}
	}

	static void AssignRegionTo(Array array, TensorRegion region)
	{
		if (!array.GetType().GetElementType().IsPrimitive)
			throw new ArgumentException("A region cannot be written into an array of this element type.");

		var elementSize = region.Value.ElementSize;
		var bytes = new byte[region.Value.ByteLength];
		region.Value.CopyBytesTo(bytes);

		if (!BitConverter.IsLittleEndian)
			Tensor.SwapElements(bytes, elementSize);

		var runs = new TensorRegion.Runs(ShapeOf(array), region.OffsetArray, region.Value.ShapeArray);

		while (runs.MoveNext())
			Buffer.BlockCopy(bytes, runs.RegionStart * elementSize, array, runs.WholeStart * elementSize,
				runs.Count * elementSize);
	}

	/// <summary>
	/// Copies a region out of a tensor property together with the age the property has, inside
	/// the journal lock, and hands both to <paramref name="reader"/> before the lock is released
	/// (docs/tensor-large.md, "Node: reading a region"). What the reader queues is therefore in
	/// order with the notifications of the property.
	/// </summary>
	internal void ReadRegion(PropertyDef pt, int[] offset, int[] size, Action<ulong, Tensor> reader)
	{
		lock (journalSync)
		{
			TryGetPropertyValue(pt.Name, out var value);

			var tensor = value as Tensor ?? (value as RaggedTensor)?.Values;
			var array = tensor == null && value != null && Tensor.IsRectangularArrayType(value.GetType())
				? (Array)value
				: null;

			if (tensor == null && array == null)
				throw new ArgumentException($"Property `{pt.Name}` holds no tensor to take a region of.");

			var shape = tensor != null ? tensor.ShapeArray : ShapeOf(array);

			if (!TensorRegion.Fits(shape, offset, size))
				throw new ArgumentException(
					$"Property `{pt.Name}` is {DescribeTensor(value, tensor, array)} " +
					$"and {TensorRegion.DescribeMissing(offset, size)}.");

			reader(
				ages[pt.Index] ?? 0,
				tensor != null ? tensor.CopyRegion(offset, size) : Tensor.CopyRegionOf(array, offset, size));
		}
	}

	/// <summary>
	/// The answer to a reattach (docs/tensor-reattach.md, "Node"). A property the proxy named
	/// in <paramref name="proxyAges"/> is compared by its own age: nothing when the proxy is
	/// current, the boxes that changed when the change log reaches back to the proxy's age,
	/// and the whole value otherwise. Any other property is sent whole when it was modified
	/// after <paramref name="age"/> or is in <paramref name="always"/>. Runs inside the
	/// journal lock of the caller.
	/// </summary>
	internal Map<ushort, PropertyValue> SerializeDelta(
		ulong age,
		ICollection<ushort> always,
		IDictionary<ushort, ulong> proxyAges,
		int maximumBoxes,
		Func<IReadOnlyList<long>, bool> boxesFit,
		out Map<ushort, object> regions,
		Func<PropertyDef, bool> readable = null)
	{
		regions = null;

		if (proxyAges == null || proxyAges.Count == 0)
			return SerializeAfter(age, always, readable);

		if (!resource.TryGetTarget(out var res))
			throw new Exception("Resource no longer available.");

		var dynamicResource = res as IDynamicResource;
		var props = new Map<ushort, PropertyValue>();

		if (dynamicResource != null)
			foreach (var kv in SerializeAfter(age, always, readable))
				if (!proxyAges.ContainsKey(kv.Key))
					props.Add(kv.Key, kv.Value);

		foreach (var pt in definition.Properties)
		{
			var index = pt.Index;

			if (readable != null && !readable(pt))
				continue;

			if (index >= ages.Count)
				continue;

			object Value() => dynamicResource != null
				? dynamicResource.GetResourceProperty(index)
				: ReadProperty(pt, res);

			if (!proxyAges.TryGetValue(index, out var proxyAge))
			{
				if (dynamicResource == null && (ages[index] > age || (always != null && always.Contains(index))))
					props.Add(index, new PropertyValue(Value(), ages[index], modificationDates[index]));

				continue;
			}

			var current = ages[index] ?? 0;

			// The proxy has shown that its copy is current, whatever this connection skipped.
			if (proxyAge == current)
				continue;

			var value = Value();

			if (proxyAge < current && regionLogs != null && regionLogs.TryGetValue(index, out var log))
			{
				var tensor = value as Tensor ?? (value as RaggedTensor)?.Values;
				var array = tensor == null && value != null && Tensor.IsRectangularArrayType(value.GetType())
					? (Array)value
					: null;

				var boxes = tensor != null || array != null
					? log.Since(proxyAge, tensor != null ? tensor.ShapeArray : ShapeOf(array), maximumBoxes)
					: null;

				if (boxes != null)
				{
					// The boxes of one property are taken or left together, and are measured
					// before any element is copied.
					long elementSize = Tensor.GetElementSize(tensor != null
						? tensor.ElementType
						: Tensor.GetElementIdentifier(array.GetType().GetElementType()).Value);
					var bytes = new long[boxes.Count];

					for (var i = 0; i < bytes.Length; i++)
					{
						bytes[i] = elementSize;
						foreach (var extent in boxes[i].Item2)
							bytes[i] *= extent;
					}

					if (boxesFit == null || boxesFit(bytes))
					{
						var wire = new object[boxes.Count];

						for (var i = 0; i < wire.Length; i++)
						{
							var (offset, size) = boxes[i];
							var elements = tensor != null
								? tensor.CopyRegion(offset, size)
								: Tensor.CopyRegionOf(array, offset, size);

							wire[i] = new object[] { SharedPropertyPacket.ToWire(offset), elements };
						}

						regions ??= new Map<ushort, object>();
						regions.Add(index, new object[] { current, modificationDates[index], proxyAge, wire });
						continue;
					}
				}
			}

			props.Add(index, new PropertyValue(value, ages[index], modificationDates[index]));
		}

		return props;
	}

	static int[] ShapeOf(Array array)
	{
		var shape = new int[array.Rank];

		for (var i = 0; i < shape.Length; i++)
			shape[i] = array.GetLength(i);

		return shape;
	}

	/// <summary>
	/// Notify listeners that a property was modified.
	/// </summary>
	/// <param name="propertyName"></param>
	/// <param name="newValue"></param>
	/// <param name="oldValue"></param>
	public void Modified([CallerMemberName] string propertyName = "")
	{
		if (loading)
			return;

		object value;
		if (TryGetPropertyValue(propertyName, out value))
		{
			var pt = definition.GetPropertyDefByName(propertyName);
			EmitModification(pt, value);
		}
	}

	/// <summary>
	/// Notifies listeners that part of a tensor property was changed in place. The attached
	/// peers receive only the region: <paramref name="offset"/> is where it starts and
	/// <paramref name="size"/> its extent, one entry per dimension. The shape of the tensor
	/// must not have changed; a change of shape is published with <see cref="Modified"/>.
	/// </summary>
	public void ModifiedRegion(string propertyName, int[] offset, int[] size)
	{
		if (loading)
			return;

		var pt = definition.GetPropertyDefByName(propertyName);
		if (pt == null)
			throw new ArgumentException($"`{definition.Name}` has no property `{propertyName}`.", nameof(propertyName));

		if (offset == null)
			throw new ArgumentNullException(nameof(offset));
		if (size == null)
			throw new ArgumentNullException(nameof(size));

		if (TryGetPropertyValue(propertyName, out var value))
			EmitRegionModification(pt, value, offset, size);
	}



	//        internal void EmitResourceEvent(string name, string[] users, EpConnection[] connections, object[] args)

	internal void EmitCustomResourceEvent(object issuer, Func<Session, bool> receivers, EventDef eventDef, object value)
	{
		// An event argument that is a QuantizedTensor breaking its own rules is refused before
		// it is journaled or sent (docs/tensor-quantized.md, "Validation").
		QuantizedTensor.Refuse(value);

		IResource res;
		if (this.resource.TryGetTarget(out res))
		{
			lock (journalSync)
			{
				var cursor = NextCursor();
				var now = DateTime.UtcNow;
				instanceModificationDate = now;
				// Receiver predicates are session-specific and cannot be replayed safely.
				CommitJournal(res, new ResourceJournalEntry(
					cursor,
					now,
					ResourceJournalEntryKind.EventOccurred,
					eventDef.Index,
					value), false);
				CustomEventOccurred?.Invoke(new CustomEventOccurredInfo(
					res, eventDef, receivers, issuer, value, cursor, now));
			}
		}
	}

	internal void EmitResourceEvent(EventDef eventDef, object value)
	{
		IResource res;
		if (this.resource.TryGetTarget(out res))
		{
			EmitResourceEventCore(res, eventDef, value);
		}
	}

	internal void EmitResourceEventByIndex(ushort eventIndex, object value)
	{
		IResource res;
		if (this.resource.TryGetTarget(out res))
		{
			var eventDef = definition.GetEventDefByIndex(eventIndex);
			EmitResourceEventCore(res, eventDef, value);
		}
	}

	internal void EmitCustomResourceEventByIndex(object issuer, Func<Session, bool> receivers, ushort eventIndex, object value)
	{
		IResource res;
		if (this.resource.TryGetTarget(out res))
		{
			var eventDef = definition.GetEventDefByIndex(eventIndex);
			EmitCustomResourceEvent(issuer, receivers, eventDef, value);
		}
	}

	void EmitResourceEventCore(IResource res, EventDef eventDef, object value)
	{
		if (eventDef == null)
			return;

		var mismatch = TruTensor.DescribeMismatch(eventDef.ArgumentType, value);
		if (mismatch != null)
			throw new ArgumentException($"Event `{eventDef.Name}` {mismatch}");

		QuantizedTensor.Refuse(value);

		lock (journalSync)
		{
			var cursor = NextCursor();
			var now = DateTime.UtcNow;
			instanceModificationDate = now;
			CommitJournal(res, new ResourceJournalEntry(
				cursor,
				now,
				ResourceJournalEntryKind.EventOccurred,
				eventDef.Index,
				value), eventDef.Historical);
			EventOccurred?.Invoke(new EventOccurredInfo(res, eventDef, value, cursor, now));
		}
	}

	ResourceCursor NextCursor()
	{
		instanceAge++;
		return new ResourceCursor(streamGeneration, instanceAge);
	}

	void CommitJournal(IResource res, ResourceJournalEntry entry, bool retain)
	{
		if (store is IResourceJournalStore journal &&
			!journal.AppendJournalEntry(res, entry, retain))
			throw new InvalidOperationException(
				$"The store rejected resource journal revision {entry.Cursor} for `{Link}`.");
	}

	/// <summary>
	/// Calls <paramref name="reader"/> with the current value of a property and the revision and
	/// time of its last modification, while no modification of the resource is published. A
	/// store that writes a value later than it was modified uses it to write the value together
	/// with the age it has. A tensor that is being changed in place may already hold elements
	/// that are not published yet; the age is never ahead of the content. The reader runs inside
	/// the instance's journal lock and must not wait for anything that modifies the resource.
	/// </summary>
	/// <returns>False when the resource is gone or has no such property.</returns>
	public bool ReadProperty(PropertyDef propertyDef, Action<object, ulong?, DateTime?> reader)
	{
		if (propertyDef == null)
			throw new ArgumentNullException(nameof(propertyDef));
		if (reader == null)
			throw new ArgumentNullException(nameof(reader));

		if (!resource.TryGetTarget(out _))
			return false;

		lock (journalSync)
		{
			if (propertyDef.Index >= ages.Count || !TryGetPropertyValue(propertyDef.Name, out var value))
				return false;

			reader(value, ages[propertyDef.Index], modificationDates[propertyDef.Index]);
			return true;
		}
	}

	/// <summary>Reads retained changes from this resource's owning store.</summary>
	public ResourceJournalPage QueryJournal(ResourceJournalQuery query)
	{
		query?.EnsureValid();

		if (query != null && query.State)
		{
			// Only a historical property has a retained history to build a state from; for
			// any other the answer would be an empty page that reads as "never modified".
			var pt = definition.GetPropertyDefByIndex(query.MemberIndex.Value);
			if (pt == null)
				throw new ArgumentException($"`{definition.Name}` has no property with index {query.MemberIndex.Value}.");
			if (!pt.Historical)
				throw new InvalidOperationException(
					$"Property `{pt.Name}` is not historical, so the journal holds no state of it.");
		}

		lock (journalSync)
		{
			if (resource.TryGetTarget(out var res) && store is IResourceJournalStore journal)
			{
				var page = journal.QueryJournal(res, query ?? new ResourceJournalQuery());
				var cursor = new ResourceCursor(streamGeneration, instanceAge);
				if (page.HighWatermark == cursor)
					return page;

				return new ResourceJournalPage(
					page.OldestAvailable,
					cursor,
					page.Next,
					page.CursorExpired,
					page.HasMore,
					page.Entries);
			}

			var currentCursor = new ResourceCursor(streamGeneration, instanceAge);
			return new ResourceJournalPage(currentCursor, currentCursor, query?.After ?? currentCursor,
				false, false, Array.Empty<ResourceJournalEntry>());
		}
	}

	/// <summary>
	/// Runs an attach/replay operation against an atomic resource high-watermark.
	/// Emission uses the same lock, so notifications after the callback are live
	/// changes strictly newer than the captured cursor.
	/// </summary>
	internal T SynchronizeJournal<T>(Func<ResourceCursor, T> action)
	{
		lock (journalSync)
			return action(new ResourceCursor(streamGeneration, instanceAge));
	}

	internal void ObserveRemoteCursor(ResourceCursor cursor, DateTime recordedAt)
	{
		lock (journalSync)
		{
			if (streamGeneration != cursor.Generation)
			{
				streamGeneration = cursor.Generation;
				instanceAge = cursor.Revision;
			}
			else if (cursor.Revision > instanceAge)
				instanceAge = cursor.Revision;

			if (recordedAt > instanceModificationDate)
				instanceModificationDate = recordedAt;
		}
	}

	internal bool IsNewerPropertyRevision(ushort index, ResourceCursor cursor)
	{
		lock (journalSync)
		{
			if (streamGeneration != cursor.Generation)
				return true;
			return index >= ages.Count || !ages[index].HasValue || ages[index].Value < cursor.Revision;
		}
	}

	internal void ApplyRemotePropertyModification(
		PropertyDef propertyDef,
		object value,
		ResourceCursor cursor,
		DateTime recordedAt,
		TensorRegion region = null,
		int[] regionOffset = null,
		IReadOnlyList<TensorRegion> regions = null,
		TensorHead head = null)
	{
		if (!resource.TryGetTarget(out var res))
			return;

		lock (journalSync)
		{
			ObserveRemoteCursor(cursor, recordedAt);

			// What a relayed region builds on is the age this copy had: the region was applied
			// only because that is the age the node named.
			var baseAge = ages[propertyDef.Index] ?? 0;

			ages[propertyDef.Index] = cursor.Revision;
			modificationDates[propertyDef.Index] = recordedAt;

			// A relay answers the reattach of its own subscribers from the same kind of log.
			if (regions != null)
				foreach (var box in regions)
					LogRegion(propertyDef.Index, baseAge, cursor.Revision, box.OffsetArray, box.Value.ShapeArray);
			else if (region != null)
				LogRegion(propertyDef.Index, baseAge, cursor.Revision, region.OffsetArray, region.Value.ShapeArray);
			else if (regionOffset != null && head != null)
				LogRegion(propertyDef.Index, baseAge, cursor.Revision, regionOffset, head.ShapeArray);
			else
				ClearRegionLog(propertyDef.Index);

			PropertyModified?.Invoke(new PropertyModificationInfo(
				res, propertyDef, value, cursor, recordedAt, region, baseAge, regionOffset, regions, head));
		}
	}

	internal void ApplyRemoteEvent(
		EventDef eventDef,
		object value,
		ResourceCursor cursor,
		DateTime recordedAt)
	{
		if (!resource.TryGetTarget(out var res))
			return;

		lock (journalSync)
		{
			ObserveRemoteCursor(cursor, recordedAt);
			EventOccurred?.Invoke(new EventOccurredInfo(res, eventDef, value, cursor, recordedAt));
		}
	}


	/// <summary>
	/// Get the value of a given property by name.
	/// </summary>
	/// <param name="name">Property name</param>
	/// <param name="value">Output value</param>
	/// <returns>True, if the resource has the property.</returns>
	public bool TryGetPropertyValue(string name, out object value)
	{
		var pt = definition.GetPropertyDefByName(name);

		IResource res;
		if (resource.TryGetTarget(out res))
		{
			if (res is IDynamicResource dynamicResource)
			{
				value = dynamicResource.GetResourceProperty(pt.Index);
				return true;
			}
			else if (pt != null && pt.PropertyInfo != null)
			{
				value = pt.PropertyInfo.GetValue(res, null);
				return true;
			}
		}

		value = null;
		return false;
	}

	public object GetPropertyValueOrDefault(string name, object defaultValue = null)
	{
		object value;
		if (TryGetPropertyValue(name, out value))
			return value;
		else
			return defaultValue;
	}

	/// <summary>
	/// Store responsible for creating and keeping the resource.
	/// </summary>
	public IStore Store
	{
		get { return store; }
	}

	public bool IsDestroyed { get; private set; }

	/// <summary>
	/// The unique and permanent link to the resource: the path that
	/// <see cref="Warehouse.Get{T}(string, IResourceContext)"/> resolves back to it. It is the
	/// store's <see cref="IStore.Link(IResource)"/>, which starts with the store's name.
	/// </summary>
	public string Link
	{
		get
		{
			IResource res;
			if (this.resource.TryGetTarget(out res))
			{
				if (res == res.Instance.store)
					return name; // root store
				else
					return store.Link(res);
			}
			else
				return null;
		}
	}

	public AsyncBag<T> Children<T>(string name = null) where T : IResource
	{
		IResource res;
		if (this.resource.TryGetTarget(out res))
		{
			return store.Children<T>(res, name);
		}
		else
			return new AsyncBag<T>(null);
	}

	public AsyncBag<T> Parents<T>(string name = null) where T : IResource
	{
		IResource res;
		if (this.resource.TryGetTarget(out res))
		{
			return store.Parents<T>(res, name);
		}
		else
			return new AsyncBag<T>(default(T[]));
	}


	/// <summary>
	/// Instance name.
	/// </summary>
	public string Name
	{
		get { return name; }
		set { name = value; }
	}


	/// <summary>
	/// Resource managed by this instance.
	/// </summary>
	public IResource Resource
	{
		get
		{
			IResource res;
			if (this.resource.TryGetTarget(out res))
			{
				return res;
			}
			else
				return null;
		}
	}

	/// <summary>
	/// Resource TypeDef describes the properties, functions and events of the resource.
	/// </summary>
	public TypeDef Definition
	{
		get { return definition; }
 
	}

	/// <summary>
	/// Check for permission.
	/// </summary>
	/// <param name="session">Caller sessions.</param>
	/// <param name="action">Action type</param>
	/// <param name="member">Function, property or event to check for permission.</param>
	/// <param name="inquirer">Permission inquirer.</param>
	/// <returns>Ruling.</returns>
	public Ruling Applicable(Session session, ActionType action, MemberDef member, object inquirer = null)
	{
		var context = MakeManagerContext(session, action, member, inquirer);
		return Warehouse.EvaluatePermissions(context, managers.ToArray());
	}

	/// <summary>
	/// Evaluates the Warehouse defaults and this resource's manager snapshot.
	/// </summary>
	public ResourceManagerEvaluation EvaluateManagers(
		Session session,
		ActionType action,
		MemberDef member,
		object inquirer = null)
	{
		var context = MakeManagerContext(session, action, member, inquirer);
		return Warehouse.EvaluateManagers(context, managers.ToArray());
	}

	ResourceManagerContext MakeManagerContext(
		Session session,
		ActionType action,
		MemberDef member,
		object inquirer)
	{
		resource.TryGetTarget(out var res);
		return new ResourceManagerContext(
			Warehouse,
			inquirer as EpConnection,
			session,
			res,
			member,
			action,
			inquirer,
			member?.MemberPolicyAttributes);
	}

	/// <summary>
	/// Execution managers.
	/// </summary>
	public AutoList<IResourceManager, Instance> Managers => managers;

	void ManagerAdded(Instance instance, IResourceManager manager)
	{
		if (manager != null && Warehouse.IsRegisteredManager(manager))
			return;

		managers.Remove(manager);
		throw new InvalidOperationException(
			$"Resource manager `{manager?.GetType()}` must be registered with this Warehouse before it is attached.");
	}

	public readonly Warehouse Warehouse;
	/// <summary>
	/// Create new instance.
	/// </summary>
	/// <param name="id">Instance Id.</param>
	/// <param name="name">Name of the instance.</param>
	/// <param name="resource">Resource to manage.</param>
	/// <param name="store">Store responsible for the resource.</param>
	public Instance(
		Warehouse warehouse,
		uint id,
		string name,
		IResource resource,
		IStore store,
		ulong age = 0,
		string resourceKey = null)
	{
		this.Warehouse = warehouse;
		this.store = store;
		this.resource = new WeakReference<IResource>(resource);
		this.id = id;
		this.name = name ?? "";
		this.instanceAge = age;
		this.streamGeneration = Guid.NewGuid();

		if (store is IResourceJournalStore journal)
		{
			var cursor = journal.OpenJournal(
				resource,
				resourceKey ?? name ?? string.Empty,
				new ResourceCursor(streamGeneration, instanceAge));
			streamGeneration = cursor.Generation;
			instanceAge = Math.Max(instanceAge, cursor.Revision);
		}

		//this.attributes = new KeyList<string, object>(this);
		//children = new AutoList<IResource, Instance>(this);
		//parents = new AutoList<IResource, Instance>(this);
		managers = new AutoList<IResourceManager, Instance>(this);
		managers.OnAdd += ManagerAdded;
		//children.OnAdd += Children_OnAdd;
		//children.OnRemoved += Children_OnRemoved;
		//parents.OnAdd += Parents_OnAdd;
		//parents.OnRemoved += Parents_OnRemoved;

		resource.OnDestroy += Resource_OnDestroy;

		if (resource is IDynamicResource dynamicResource)
		{
			this.definition = dynamicResource.ResourceDefinition;
			warehouse.RegisterDynamicTypeDef(this.definition);
		}
		else
		{
			this.definition = warehouse.GetLocalTypeDefByType(resource.GetType());
		}

		// set ages
		for (var i = 0; i < definition.Properties.Length; i++)
		{
			ages.Add(0);
			modificationDates.Add(DateTime.MinValue);
		}


		// connect events
		if (!(resource is EpResource))
		{
			if (resource is IDynamicResourceEventSource dynamicEventSource)
				dynamicEventSource.ResourceEventOccurred += EmitResourceEventByIndex;

			Type t = ResourceProxy.GetBaseType(resource);

			var events = t.GetTypeInfo().GetEvents(BindingFlags.Public | BindingFlags.Instance);

			var emitEventByIndexMethod = GetType().GetMethod("EmitResourceEventByIndex", BindingFlags.Instance | BindingFlags.NonPublic);
			var emitCustomEventByIndexMethod = GetType().GetMethod("EmitCustomResourceEventByIndex", BindingFlags.Instance | BindingFlags.NonPublic);

			foreach (var evt in definition.Events)
			{

				if (evt.EventInfo == null)
					continue;

				var eventGenericType = evt.EventInfo.EventHandlerType.GetGenericTypeDefinition();

				if (eventGenericType == typeof(ResourceEventHandler<>))
				{

					var dm = new DynamicMethod("_", null,
					   new Type[] { typeof(Instance), evt.EventInfo.EventHandlerType.GenericTypeArguments[0] },
					   typeof(Instance).Module, true);


					var il = dm.GetILGenerator();
					il.Emit(OpCodes.Ldarg_0);
					il.Emit(OpCodes.Ldc_I4, (int)evt.Index);
					il.Emit(OpCodes.Ldarg_1);
					il.Emit(OpCodes.Box, evt.EventInfo.EventHandlerType.GenericTypeArguments[0]);
					il.Emit(OpCodes.Callvirt, emitEventByIndexMethod);
					il.Emit(OpCodes.Nop);
					il.Emit(OpCodes.Ret);


					var proxyDelegate = dm.CreateDelegate(evt.EventInfo.EventHandlerType, this);

					//ResourceEventHandler<object> proxyDelegate = new ResourceEventHandler<object>((args) => EmitResourceEvent(evt, args));
					evt.EventInfo.AddEventHandler(resource, proxyDelegate);


				}
				else if (eventGenericType == typeof(CustomResourceEventHandler<>))
				{
					var dm = new DynamicMethod("_", null,
					   new Type[] { typeof(Instance), typeof(object), typeof(Func<Session, bool>),
					   evt.EventInfo.EventHandlerType.GenericTypeArguments[0] },
					   typeof(Instance).Module, true);


					var il = dm.GetILGenerator();
					il.Emit(OpCodes.Ldarg_0);
					il.Emit(OpCodes.Ldarg_1);
					il.Emit(OpCodes.Ldarg_2);
					il.Emit(OpCodes.Ldc_I4, (int)evt.Index);
					il.Emit(OpCodes.Ldarg_3);
					il.Emit(OpCodes.Box, evt.EventInfo.EventHandlerType.GenericTypeArguments[0]);
					il.Emit(OpCodes.Callvirt, emitCustomEventByIndexMethod);
					il.Emit(OpCodes.Nop);
					il.Emit(OpCodes.Ret);


					var proxyDelegate = dm.CreateDelegate(evt.EventInfo.EventHandlerType, this);

					evt.EventInfo.AddEventHandler(resource, proxyDelegate);
				}

			}

		}
	}

	private void Resource_OnDestroy(object sender)
	{
		IsDestroyed = true;
		Destroyed?.Invoke((IResource)sender);
	}
}
