using Esiur.Resource;

#nullable enable

namespace Esiur.Data;

/// <summary>
/// The values of the two messages of a stream that are lists of one item (docs/stream-items.md):
/// <c>Chunk</c>, <c>[Value]</c>, and <c>PullStream</c>, <c>[Execution]</c>. Items after those are
/// a later version's, and are never read.
/// </summary>
internal static class StreamItems
{
    /// <summary>The value of a <c>Chunk</c> is not a <c>List</c> with at least one item.</summary>
    internal const string ItemError = "A stream item must be a list that starts with its value.";

    /// <summary>The value of a <c>PullStream</c> is not a <c>List</c> that starts with an integer.</summary>
    internal const string PullError = "PullStream must be a list that starts with the callback id of the stream.";

    /// <summary>
    /// The arguments of a <c>Chunk</c>. A packet with one argument has it as its value with no
    /// list around it, so the list is made here.
    /// </summary>
    internal static object?[] ComposeItem(object? value) => new object?[] { new object?[] { value } };

    /// <summary>The arguments of a <c>PullStream</c>, as those of <see cref="ComposeItem"/>.</summary>
    internal static object[] ComposePull(uint execution) => new object[] { new object[] { execution } };

    /// <summary>
    /// The <c>Value</c> of a <c>Chunk</c>, measured and not decoded: it is decoded as the outermost
    /// value, so that <c>MaximumValueDepth</c> counts from it.
    /// </summary>
    /// <exception cref="CallValueException">There is none (a <c>ParseError</c>).</exception>
    internal static PlainTdu ReadItem(PlainTdu? tdu)
        => FirstItem(tdu) ?? throw new CallValueException(ItemError);

    /// <summary>The <c>Execution</c> of a <c>PullStream</c>: an integer that is a callback id, of any width.</summary>
    /// <exception cref="CallValueException">It is anything else (a <c>ParseError</c>).</exception>
    internal static uint ReadPull(PlainTdu tdu, Warehouse warehouse)
    {
        if (FirstItem(tdu) is PlainTdu item
            && IsInteger(item.Identifier)
            && Leases.TryUnsigned(Codec.ParseSync(item, warehouse), out var execution)
            && execution <= uint.MaxValue)
            return (uint)execution;

        throw new CallValueException(PullError);
    }

    /// <summary>The first item of a list; null for anything else and for an empty list.</summary>
    static PlainTdu? FirstItem(PlainTdu? value)
    {
        if (!(value is PlainTdu list) || list.Identifier != TduIdentifier.List || list.PayloadLength == 0)
            return null;

        // No limit but the list: the packet around it was measured against the configured one.
        var item = PlainTdu.Parse(
            list.Data, list.PayloadOffset, (uint)(list.PayloadOffset + list.PayloadLength));

        if (item.Class == TduClass.Invalid)
            throw new CallValueException("The first item of the list is cut short.");

        return item;
    }

    static bool IsInteger(TduIdentifier identifier)
    {
        switch (identifier)
        {
            case TduIdentifier.UInt8:
            case TduIdentifier.UInt16:
            case TduIdentifier.UInt32:
            case TduIdentifier.UInt64:
            case TduIdentifier.Int8:
            case TduIdentifier.Int16:
            case TduIdentifier.Int32:
            case TduIdentifier.Int64:
                return true;
            default:
                return false;
        }
    }
}
