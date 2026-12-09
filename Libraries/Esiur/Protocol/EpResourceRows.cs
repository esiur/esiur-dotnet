using System;
using System.Collections;
using System.Linq;
using Esiur.Core;
using Esiur.Data;
using Esiur.Data.Types;
using Esiur.Resource;

namespace Esiur.Protocol;

// The rows of a ragged property (docs/tensor-ragged.md, "Region updates and region writes"):
// GetRows reads a run of rows as one region of the values tensor, SetRows writes one.
public partial class EpResource
{
    // How many reads GetRows makes at most: it fails when the offsets change under the third.
    const int RowsRetries = 3;

    sealed class HeldRows
    {
        internal int[] Shape;
        internal uint[][] Offsets;
        internal TruIdentifier Element;
        // The loaded copy, when it can answer a read itself.
        internal RaggedTensor Loaded;
        // Taken with the offsets, in the same lock: the offsets counter, the definition
        // generation and the age of the property.
        internal long Counter;
        internal long Definition;
        internal ulong Age;
    }

    /// <summary>
    /// The rows a ragged property has as this proxy holds it: its shape and offsets, from the head
    /// of an unloaded or loading property or from the loaded copy.
    /// </summary>
    /// <exception cref="ArgumentException">The property is not ragged, named as the region messages name it.</exception>
    HeldRows RowsOf(PropertyDef pt)
    {
        var index = pt.Index;
        TensorHead head;
        object value;
        bool loading;
        long counter, definition;
        ulong age;

        // The offsets change before the age does (TakeState, then the age), so an age taken
        // after them is never newer than they are: at worst older, and a write on it conflicts.
        lock (_tensorSync)
        {
            _heads.TryGetValue(index, out head);
            value = _properties[index];
            loading = _loads.ContainsKey(index);
            counter = OffsetsCounter_NoLock(index);
            definition = _definitionChanges;
            age = Instance.GetAge(index) ?? 0;
        }

        if (head?.Ragged != null)
            return new HeldRows
            {
                Shape = head.Ragged.Shape,
                Offsets = head.Ragged.Offsets,
                Element = head.ElementType,
                Counter = counter,
                Definition = definition,
                Age = age,
            };

        if (head == null && value is RaggedTensor ragged)
            return new HeldRows
            {
                Shape = ragged.ShapeArray,
                Offsets = ragged.Offsets,
                Element = ragged.ElementType,
                Loaded = loading ? null : ragged,
                Counter = counter,
                Definition = definition,
                Age = age,
            };

        var description = head != null
            ? head.ToString()
            : value is Tensor tensor ? tensor.ToString() : pt.ValueType?.ToString();

        if (description == null || (head == null && !(value is Tensor) && pt.ValueType is TruRagged))
            throw new ArgumentException($"Property `{pt.Name}` holds no ragged value to take rows of.");

        throw new ArgumentException($"Property `{pt.Name}` is {description} and has no rows.");
    }

    static void CheckRows(string name, int rowCount, int first, int count, string doing)
    {
        if (first < 0 || count < 0 || first > rowCount - count)
            throw new ArgumentOutOfRangeException(null,
                $"Property `{name}` has {rowCount} rows; {doing} {count} rows from row {first}.");
    }

    static int[] RowsShape(int[] shape, int count)
    {
        var rows = (int[])shape.Clone();
        rows[0] = count;
        return rows;
    }

    /// <summary>
    /// Reads rows <paramref name="first"/> to <paramref name="first"/> + <paramref name="count"/>
    /// of a ragged property, as a ragged value of those rows with its offsets rebased to 0. The
    /// rows are one run of the values tensor, computed from the offsets the proxy holds and read
    /// as a region; a loaded copy answers itself. When a whole value or a head arrives while the
    /// run is read, whether the read succeeds or fails, the offsets may have changed and the run is
    /// computed and read again. When the reply's age is not the age the proxy holds, or the
    /// property cannot be trusted, the proxy has missed a value: the whole state is asked for and
    /// the run read again. At most three reads are made.
    /// </summary>
    public AsyncReply<RaggedTensor> GetRows(string name, int first, int count)
    {
        RequireProperty(name);
        var reply = new AsyncReply<RaggedTensor>();

        void Attempt(int changes)
        {
            PropertyDef pt;
            HeldRows rows;

            try
            {
                pt = RequireProperty(name);
                rows = RowsOf(pt);
                CheckRows(pt.Name, rows.Shape[0], first, count, "GetRows cannot read");
            }
            catch (Exception ex)
            {
                reply.TriggerError(ex);
                return;
            }

            if (rows.Loaded != null)
            {
                reply.Trigger(rows.Loaded.Rows(first, count));
                return;
            }

            var region = RaggedTensor.RowsRegion(rows.Shape, rows.Offsets, first, count);
            var shape = RowsShape(rows.Shape, count);

            // Nothing to read: no rows, or rows without elements.
            if (count == 0 || region.Size[0] == 0)
            {
                var empty = (Tensor)Activator.CreateInstance(Tensor.GetTensorClrType(rows.Element), new object[] { region.Size });
                reply.Trigger(RaggedTensor.FromParts(shape, region.Offsets, empty));
                return;
            }

            var index = pt.Index;

            // Every notification up to the reply's age has arrived before it: a whole value or a
            // head among them, or a change of definition, may have changed the offsets the run
            // came from. The counter was taken with the offsets.
            bool Moved() => OffsetsMoved(index, rows.Counter, rows.Definition);

            void Changed()
            {
                if (changes + 1 >= RowsRetries)
                    reply.TriggerError(new InvalidOperationException(
                        $"The rows of `{pt.Name}` changed {RowsRetries} times while they were read."));
                else
                    Attempt(changes + 1);
            }

            Exception Missed(ulong age) => new InvalidOperationException(
                $"The rows of `{pt.Name}` cannot be read: the node has revision {age} of the property " +
                $"and this proxy holds revision {Instance.GetAge(index) ?? 0}.");

            if (_connection == null)
            {
                reply.TriggerError(new InvalidOperationException("The resource has no connection."));
                return;
            }

            _connection.SendGetPropertyRegion(_instanceId, index, region.Offset, region.Size,
                (age, values) =>
                {
                    if (Moved())
                    {
                        Changed();
                        return;
                    }

                    bool untrusted;
                    lock (_unsynchronized)
                        untrusted = _unsynchronized.ContainsKey(index);

                    // The proxy holds another revision than the one read, with every notification
                    // up to it arrived: it has missed a value, which may have had other offsets.
                    if (untrusted || age != (Instance.GetAge(index) ?? 0))
                    {
                        if (changes + 1 >= RowsRetries)
                        {
                            reply.TriggerError(Missed(age));
                            return;
                        }

                        ResynchronizeProperty(index, age).Then(merged =>
                        {
                            if (merged)
                                Attempt(changes + 1);
                            else
                                reply.TriggerError(Missed(age));
                        }).Error(_ => reply.TriggerError(Missed(age)));
                        return;
                    }

                    try
                    {
                        reply.Trigger(RaggedTensor.FromParts(shape, region.Offsets, values));
                    }
                    catch (Exception ex)
                    {
                        reply.TriggerError(ex);
                    }
                },
                ex =>
                {
                    // A run of offsets that changed may be outside the values tensor the node now has.
                    if (Moved())
                        Changed();
                    else
                        reply.TriggerError(ex);
                });
        }

        Attempt(0);
        return reply;
    }

    /// <summary>Typed form of <see cref="GetRows(string, int, int)"/>.</summary>
    public AsyncReply<RaggedTensor<T>> GetRows<T>(string name, int first, int count) where T : unmanaged
    {
        var reply = new AsyncReply<RaggedTensor<T>>();

        GetRows(name, first, count).Then(value =>
        {
            if (value is RaggedTensor<T> typed)
                reply.Trigger(typed);
            else
                reply.TriggerError(new InvalidCastException(
                    $"The rows are {value} and not a ragged tensor of {typeof(T).Name}."));
        }).Error(ex => reply.TriggerError(ex));

        return reply;
    }

    // Marks a property and asks for the whole state; true when the property was merged.
    AsyncReply<bool> ResynchronizeProperty(ushort index, ulong age)
    {
        var reply = new AsyncReply<bool>();

        lock (_unsynchronized)
            if (!_unsynchronized.TryGetValue(index, out var newest) || age > newest)
                _unsynchronized[index] = age;

        if (_connection == null)
        {
            reply.Trigger(false);
            return reply;
        }

        _connection.Resynchronize(this).Then(_ =>
        {
            bool marked;
            lock (_unsynchronized)
                marked = _unsynchronized.ContainsKey(index);
            reply.Trigger(!marked);
        }).Error(ex => reply.TriggerError(ex));

        return reply;
    }

    /// <summary>
    /// Writes rows from row <paramref name="first"/> of a ragged property whose lengths equal the
    /// ones it has: the rows are converted by rule 2r against the declaration, with the first
    /// size the number of rows given, compared with the offsets the proxy holds, and sent as one
    /// region of the values tensor with <c>Base</c> the age the proxy holds, so a change it has
    /// not seen yet makes the write fail with <c>RevisionConflict</c> instead of landing in other
    /// rows. The reply is the revision the write was given.
    /// </summary>
    /// <param name="rows">A list of rows as rule 2r takes it, or a ragged value.</param>
    public AsyncReply<ulong> SetRows(string name, int first, object rows)
    {
        var pt = RequireProperty(name);
        var index = pt.Index;
        var held = RowsOf(pt);

        var count = rows is RaggedTensor raggedRows
            ? raggedRows.RowCount
            : rows is IList list && !(rows is string) ? list.Count : -1;

        if (count < 0)
            throw new ArgumentException(
                $"SetRows writes a list of rows or a ragged value; it was given {rows?.GetType().Name ?? "null"}.");

        CheckRows(pt.Name, held.Shape[0], first, count, "SetRows cannot write");

        // Rule 2r against the declaration, the first size the number of rows given.
        var sizes = RowsShape(held.Shape, count);
        var expected = TruRagged.ForShape(held.Element, sizes);
        RaggedTensor given;

        if (rows is RaggedTensor ragged)
            given = ragged;
        else
            try
            {
                given = RaggedTensor.FromList(expected, (IList)rows);
            }
            catch (RaggedListException ex)
            {
                throw new InvalidCastException($"The rows of `{pt.Name}` cannot be written: {ex.Message}.", ex);
            }

        if (given.ElementType != held.Element || !given.ShapeArray.SequenceEqual(sizes))
            throw new ArgumentException(
                $"The rows of `{pt.Name}` from row {first} are {expected}; SetRows was given {given}.");

        var run = RaggedTensor.RowsRegion(held.Shape, held.Offsets, first, count);
        var mismatch = RaggedTensor.LengthMismatch(sizes, run.Offsets, given.Offsets);

        if (mismatch != null)
            throw new ArgumentException(
                $"Item {RaggedTensor.Position(mismatch.Value.Path)} has {mismatch.Value.Given} entries where the offsets of " +
                $"`{pt.Name}` give {mismatch.Value.Held}; SetRows keeps the row lengths.");

        // The age taken with the offsets: a value that changed them since makes the write conflict.
        return SetRegion(index, run.Offset, given.Values, held.Age);
    }
}
