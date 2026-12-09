#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;

namespace Esiur.Data;

/// <summary>
/// The content of a container while it is composed. Ordinary items are written into one growing
/// buffer; the elements of a large tensor are not, they are noted with the place they belong at.
/// The whole value is then written once, into an array of its final size
/// (<see cref="Tdu.ToArray"/>), however deep the tensors lie.
/// </summary>
internal sealed class TduBuffer
{
    byte[] bytes;
    int count;

    // What is written later: each goes before the byte at its position, in this order.
    List<(int Position, object Content)>? deferred;
    long deferredLength;

    // The type of the last item of a list, when the next may be written as TypeContinuation.
    bool hasPrevious;
    TduIdentifier previousIdentifier;
    Tru? previousMetadata;

    readonly IEnumerable? source;

    /// <param name="capacity">A guess of the bytes of the items; 0 without one.</param>
    /// <param name="source">What the items are enumerated from, if anything. Unless it is a list
    /// in memory it may reuse one tensor for several items, so elements are copied as each item
    /// is added.</param>
    internal TduBuffer(int capacity = 0, IEnumerable? source = null)
    {
        bytes = capacity > 0 ? new byte[capacity] : Array.Empty<byte>();
        this.source = source;
    }

    /// <summary>Bytes of the content, written or to be written.</summary>
    internal long Length => count + deferredLength;

    internal bool HasDeferred => deferred != null;

    /// <summary>The bytes written so far: all of them when nothing is deferred.</summary>
    internal ReadOnlySpan<byte> Written => bytes.AsSpan(0, count);

    /// <summary>Adds an item in full.</summary>
    internal void Add(in Tdu tdu)
    {
        if (!tdu.IsDeferred)
        {
            Append(tdu.Prefix ?? throw new ArgumentNullException(nameof(tdu), "The TDU has no bytes."));
            return;
        }

        var metadata = tdu.Prefix;
        AddHeader(tdu.Identifier, metadata.Length + TduContent.LengthOf(tdu.Content!));
        Append(metadata);
        AppendContent(tdu.Content!);
    }

    /// <summary>Adds the content of an item under another identifier, without its metadata.</summary>
    internal void AddContent(in Tdu tdu, TduIdentifier identifier)
    {
        if (!tdu.IsDeferred)
        {
            var content = tdu.Prefix.AsSpan((int)tdu.ContentOffset);
            AddHeader(identifier, content.Length);
            Append(content);
            return;
        }

        AddHeader(identifier, TduContent.LengthOf(tdu.Content!));
        AppendContent(tdu.Content!);
    }

    /// <summary>Adds bytes under an identifier.</summary>
    internal void AddContent(byte[] content, TduIdentifier identifier)
    {
        AddHeader(identifier, content.Length);
        Append(content);
    }

    /// <summary>Adds the items of another buffer under an identifier.</summary>
    internal void AddContent(TduBuffer content, TduIdentifier identifier)
    {
        AddHeader(identifier, content.Length);

        if (content.deferred != null)
        {
            deferred ??= new List<(int, object)>(content.deferred.Count);

            foreach (var (position, item) in content.deferred)
                deferred.Add((count + position, item));

            deferredLength += content.deferredLength;
        }

        Append(content.Written);
    }

    /// <summary>
    /// Adds an item of a list: as <c>TypeOfTarget</c> when the list's declared element
    /// <paramref name="describes"/> it, as <c>TypeContinuation</c> when its type is that of the
    /// item before it, otherwise in full. A head is written in full, and so is the item after it.
    /// </summary>
    internal void AddItem(in Tdu tdu, bool describes = false)
    {
        if (tdu.Class != TduClass.Typed)
        {
            Add(tdu);
            hasPrevious = false;
            return;
        }

        if (!tdu.Head && describes)
            AddContent(tdu, TduIdentifier.TypeOfTarget);
        else if (!tdu.Head && hasPrevious && ContinuesPrevious(tdu))
            AddContent(tdu, TduIdentifier.TypeContinuation);
        else
            Add(tdu);

        hasPrevious = !tdu.Head;
        previousIdentifier = tdu.Identifier;
        previousMetadata = tdu.Metadata;
    }

    bool ContinuesPrevious(in Tdu tdu) => tdu.MatchType(new Tdu
    {
        Identifier = previousIdentifier,
        Class = TduClass.Typed,
        Metadata = previousMetadata!,
    });

    void AddHeader(TduIdentifier identifier, long length)
    {
        Reserve(8);
        count += Tdu.WriteHeader(bytes, count, identifier, (ulong)length);
    }

    void Append(ReadOnlySpan<byte> data)
    {
        if (data.Length > bytes.Length - count)
            Reserve(data.Length);

        data.CopyTo(bytes.AsSpan(count));
        count += data.Length;
    }

    void AppendContent(object content)
    {
        var length = TduContent.LengthOf(content);

        if (source != null && !KeepsItsItems(source))
        {
            Reserve(length);
            TduContent.Write(content, bytes.AsSpan(count, (int)length));
            count += (int)length;
            return;
        }

        deferred ??= new List<(int, object)>();
        deferred.Add((count, content));
        deferredLength += length;
    }

    void Reserve(long more)
    {
        var needed = count + more;

        if (needed <= bytes.Length)
            return;

        if (needed > Tdu.MaximumLength)
            throw Tdu.TooLarge();

        Array.Resize(ref bytes, (int)Math.Min(Math.Max(needed, Math.Max(64, bytes.Length * 2L)), Tdu.MaximumLength));
    }

    /// <summary>Whether all that <paramref name="source"/> enumerates exists before it is enumerated.</summary>
    static bool KeepsItsItems(IEnumerable source)
    {
        if (source is Array)
            return true;

        var type = source.GetType();
        if (!type.IsGenericType)
            return false;

        var definition = type.GetGenericTypeDefinition();
        return definition == typeof(List<>)
            || definition == typeof(VarList<>)
            || definition == typeof(Dictionary<,>.KeyCollection)
            || definition == typeof(Dictionary<,>.ValueCollection);
    }

    /// <summary>Writes the content into a span of <see cref="Length"/> bytes.</summary>
    internal void Write(Span<byte> destination)
    {
        var from = 0;

        if (deferred != null)
        {
            foreach (var (position, content) in deferred)
            {
                var plain = bytes.AsSpan(from, position - from);
                plain.CopyTo(destination);
                destination = destination.Slice(plain.Length);
                from = position;

                var length = (int)TduContent.LengthOf(content);
                TduContent.Write(content, destination.Slice(0, length));
                destination = destination.Slice(length);
            }
        }

        bytes.AsSpan(from, count - from).CopyTo(destination);
    }

    /// <summary>The content in an array of its own.</summary>
    internal byte[] ToArray()
    {
        if (Length > Tdu.MaximumLength)
            throw Tdu.TooLarge();

        var rt = new byte[(int)Length];
        Write(rt);
        return rt;
    }
}

/// <summary>
/// Content of a TDU that is not written yet (<see cref="Tdu.Content"/>): the elements of a tensor,
/// the offsets and elements of a ragged one, or the items of a container that holds some.
/// </summary>
internal static class TduContent
{
    /// <summary>
    /// The content from which a tensor is written later. A smaller one is written at once: noting
    /// its place would cost as much as the copy it saves.
    /// </summary>
    internal const int Threshold = 512;

    internal static long LengthOf(object content) => content switch
    {
        Tensor tensor => tensor.ByteLength,
        TduBuffer buffer => buffer.Length,
        RaggedTensor ragged => ragged.ContentLength,
        _ => throw new ArgumentException(content.GetType().Name, nameof(content)),
    };

    /// <summary>Writes the content into a span of <see cref="LengthOf"/> bytes.</summary>
    internal static void Write(object content, Span<byte> destination)
    {
        switch (content)
        {
            case Tensor tensor:
                tensor.CopyBytesTo(destination);
                break;
            case TduBuffer buffer:
                buffer.Write(destination);
                break;
            case RaggedTensor ragged:
                ragged.WriteContent(destination);
                break;
            default:
                throw new ArgumentException(content.GetType().Name, nameof(content));
        }
    }
}
