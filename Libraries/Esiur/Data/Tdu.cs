using Esiur.Protocol;
using System;
using System.Collections.Generic;
using System.Text;
using System.Xml.Linq;
using System.Xml.Schema;
using static Esiur.Data.Codec;

namespace Esiur.Data;

// Transmission Data Unit
public struct Tdu
{
    public TduIdentifier Identifier;
    //public int Index;
    public TduClass Class;
    //public ulong ContentLength;

    // The whole TDU; while the content is deferred, the metadata alone.
    byte[] composed;

    // Content not written yet (TduContent), or null.
    object? content;

    /// <summary>
    /// The bytes of the TDU. One that holds a large tensor is written when this is first read:
    /// the composers hand it on unread, so that its elements are copied once, into the buffer
    /// of the outermost value (<see cref="TduBuffer"/>).
    /// </summary>
    public byte[] Composed
    {
        get
        {
            if (content != null)
                Settle();

            return composed;
        }
        set
        {
            composed = value;
            content = null;
        }
    }
    //public uint Offset;

    public Tru Metadata;

    public uint ContentOffset;

    /// <summary>
    /// True for a tensor head (docs/tensor-large.md, "Head"). A container writes a head in its
    /// complete typed form, never as <c>TypeOfTarget</c> or <c>TypeContinuation</c>, and the item
    /// after it in its own form too (docs/tensor-arguments.md, "Where a head is valid").
    /// </summary>
    internal bool Head;

    //public ulong Size
    //{
    //    get
    //    {
    //        if (TotalSize != ulong.MaxValue)
    //            return TotalSize;
    //        else
    //        {
    //            if (ContentLength <= 0xFF)
    //                return 2 + ContentLength;
    //            else if (ContentLength <= 0xFF_FF)
    //                return 3 + ContentLength;
    //            else if (ContentLength <= 0xFF_FF_FF)
    //                return 4 + ContentLength;
    //            else if (ContentLength <= 0xFF_FF_FF_FF)
    //                return 5 + ContentLength;
    //            else if (ContentLength <= 0xFF_FF_FF_FF_FF)
    //                return 6 + ContentLength;
    //            else if (ContentLength <= 0xFF_FF_FF_FF_FF_FF)
    //                return 7 + ContentLength;
    //            else if (ContentLength <= 0xFF_FF_FF_FF_FF_FF_FF)
    //                return 8 + ContentLength;
    //            else //if (ContentLength <= 0xFF_FF_FF_FF_FF_FF_FF_FF)
    //                return 9 + ContentLength;
    //        }
    //    }
    //}

    //private ulong TotalSize;

    public Tdu()
    {

    }

    /// <summary>The most bytes one array holds.</summary>
    internal const int MaximumLength = 0x7FFFFFC7;

    internal static Exception TooLarge()
        => new ArgumentOutOfRangeException("value", "The value is too large for one TDU.");

    /// <summary>Whether the content is still to be written.</summary>
    internal readonly bool IsDeferred => content != null;

    /// <summary>The content still to be written (<see cref="TduContent"/>), or null.</summary>
    internal readonly object? Content => content;

    /// <summary>The whole TDU; of a deferred one its metadata alone, which precedes its content.</summary>
    internal readonly byte[] Prefix => composed;

    /// <summary>Bytes of <see cref="Composed"/>, known without writing it.</summary>
    internal readonly long Length
        => content == null ? composed.LongLength : ContentOffset + TduContent.LengthOf(content);

    /// <summary>
    /// A TDU whose content (<see cref="TduContent"/>) is written later: with the value around it,
    /// or when <see cref="Composed"/> is read.
    /// </summary>
    internal static Tdu Defer(TduIdentifier identifier, Tru? metadata, object content, EpConnection? connection)
    {
        var metadataData = ComposeMetadata(identifier, metadata, connection);
        var contentLength = TduContent.LengthOf(content);
        var offset = HeaderSize((ulong)(metadataData.Length + contentLength)) + metadataData.Length;

        if (offset + contentLength > MaximumLength)
            throw TooLarge();

        return new Tdu
        {
            Identifier = identifier,
            Class = (TduClass)((byte)identifier >> 6),
            Metadata = metadata!,
            composed = metadataData,
            content = content,
            ContentOffset = (uint)offset,
        };
    }

    /// <summary>
    /// The TDU of a container of <paramref name="items"/>: written at once, with one copy, unless
    /// it holds content that is still to be written.
    /// </summary>
    internal static Tdu Of(TduIdentifier identifier, Tru? metadata, TduBuffer items, EpConnection? connection)
    {
        if (items.HasDeferred)
            return Defer(identifier, metadata, items, connection);

        var metadataData = ComposeMetadata(identifier, metadata, connection);
        var length = metadataData.Length + items.Length;
        var header = HeaderSize((ulong)length);

        if (header + length > MaximumLength)
            throw TooLarge();

        var composed = new byte[header + (int)length];
        WriteHeader(composed, 0, identifier, (ulong)length);
        metadataData.CopyTo(composed, header);
        items.Written.CopyTo(composed.AsSpan(header + metadataData.Length));

        return new Tdu
        {
            Identifier = identifier,
            Class = (TduClass)((byte)identifier >> 6),
            Metadata = metadata!,
            composed = composed,
            ContentOffset = length == 0 ? 0 : (uint)(header + metadataData.Length),
        };
    }

    static byte[] ComposeMetadata(TduIdentifier identifier, Tru? metadata, EpConnection? connection)
    {
        if (identifier != TduIdentifier.Typed)
            return Array.Empty<byte>();

        if (metadata == null)
            throw new Exception("Metadata must be provided for types.");

        ParserGuard.EnsureRemoteTypeMetadataDepth(connection, metadata);
        return metadata.Compose(connection);
    }

    void Settle()
    {
        composed = ToArray();
        content = null;
    }

    /// <summary>The same TDU with its content written, so that it refers to no tensor.</summary>
    internal readonly Tdu Settled()
    {
        var tdu = this;

        if (tdu.content != null)
            tdu.Settle();

        return tdu;
    }

    /// <summary>
    /// The bytes of the TDU after <paramref name="room"/> bytes the caller fills. Without room and
    /// without deferred content it is the array of <see cref="Composed"/> itself.
    /// </summary>
    internal readonly byte[] ToArray(int room = 0)
    {
        if (content == null && room == 0)
            return composed;

        if (room + Length > MaximumLength)
            throw TooLarge();

        var rt = new byte[room + (int)Length];

        if (content == null)
        {
            Buffer.BlockCopy(composed, 0, rt, room, composed.Length);
            return rt;
        }

        var contentLength = TduContent.LengthOf(content);
        var position = room + WriteHeader(rt, room, Identifier, (ulong)(composed.Length + contentLength));
        Buffer.BlockCopy(composed, 0, rt, position, composed.Length);
        TduContent.Write(content, rt.AsSpan(position + composed.Length));

        return rt;
    }

    public Tdu(TduIdentifier identifier)
    {
        Identifier = identifier;
        composed = new byte[0];
    }

    public Tdu(TduIdentifier identifier,
                                byte[]? data, ulong length, Tru? metadata, EpConnection? connection)
    {
        Identifier = identifier;
        //Index = (byte)identifier & 0x7;
        Class = (TduClass)((byte)identifier >> 6);
        Metadata = metadata;


        if (Class == TduClass.Fixed)
        {
            if (length == 0)
                composed = new byte[1] { (byte)identifier };
            else
                composed = DC.Combine(new byte[] { (byte)Identifier }, 0, 1, data, 0, (uint)length);
        }
        else if (Class == TduClass.Dynamic
            || Class == TduClass.Extension
            || (Class == TduClass.Typed && Identifier != TduIdentifier.Typed))
        {

            if (length == 0)
            {
                composed = new byte[1] { (byte)Identifier };
            }
            else if (length <= 0xFF)
            {
                composed = new byte[2 + length];
                composed[0] = (byte)((byte)Identifier | 0x8);
                composed[1] = (byte)length;
                ContentOffset = 2;
                Buffer.BlockCopy(data, 0, composed, 2, (int)length);
            }
            else if (length <= 0xFF_FF)
            {
                composed = new byte[3 + length];
                composed[0] = (byte)((byte)Identifier | 0x10);
                composed[1] = (byte)((length >> 8) & 0xFF);
                composed[2] = (byte)(length & 0xFF);
                ContentOffset = 3;

                Buffer.BlockCopy(data, 0, composed, 3, (int)length);
            }
            else if (length <= 0xFF_FF_FF)
            {
                composed = new byte[4 + length];
                composed[0] = (byte)((byte)Identifier | 0x18);
                composed[1] = (byte)((length >> 16) & 0xFF);
                composed[2] = (byte)((length >> 8) & 0xFF);
                composed[3] = (byte)(length & 0xFF);
                ContentOffset = 4;

                Buffer.BlockCopy(data, 0, composed, 4, (int)length);
            }
            else if (length <= 0xFF_FF_FF_FF)
            {
                composed = new byte[5 + length];
                composed[0] = (byte)((byte)Identifier | 0x20);
                composed[1] = (byte)((length >> 24) & 0xFF);
                composed[2] = (byte)((length >> 16) & 0xFF);
                composed[3] = (byte)((length >> 8) & 0xFF);
                composed[4] = (byte)(length & 0xFF);
                ContentOffset = 5;

                Buffer.BlockCopy(data, 0, composed, 5, (int)length);
            }
            else if (length <= 0xFF_FF_FF_FF_FF)
            {
                composed = new byte[6 + length];
                composed[0] = (byte)((byte)Identifier | 0x28);
                composed[1] = (byte)((length >> 32) & 0xFF);
                composed[2] = (byte)((length >> 24) & 0xFF);
                composed[3] = (byte)((length >> 16) & 0xFF);
                composed[4] = (byte)((length >> 8) & 0xFF);
                composed[5] = (byte)(length & 0xFF);
                ContentOffset = 6;

                Buffer.BlockCopy(data, 0, composed, 6, (int)length);
            }
            else if (length <= 0xFF_FF_FF_FF_FF_FF)
            {
                composed = new byte[7 + length];
                composed[0] = (byte)((byte)Identifier | 0x30);
                composed[1] = (byte)((length >> 40) & 0xFF);
                composed[2] = (byte)((length >> 32) & 0xFF);
                composed[3] = (byte)((length >> 24) & 0xFF);
                composed[4] = (byte)((length >> 16) & 0xFF);
                composed[5] = (byte)((length >> 8) & 0xFF);
                composed[6] = (byte)(length & 0xFF);
                ContentOffset = 7;
                Buffer.BlockCopy(data, 0, composed, 7, (int)length);
            }
            else //if (len <= 0xFF_FF_FF_FF_FF_FF_FF)
            {
                composed = new byte[8 + length];
                composed[0] = (byte)((byte)Identifier | 0x38);
                composed[1] = (byte)((length >> 48) & 0xFF);
                composed[2] = (byte)((length >> 40) & 0xFF);
                composed[3] = (byte)((length >> 32) & 0xFF);
                composed[4] = (byte)((length >> 24) & 0xFF);
                composed[5] = (byte)((length >> 16) & 0xFF);
                composed[6] = (byte)((length >> 8) & 0xFF);
                composed[7] = (byte)(length & 0xFF);
                ContentOffset = 8;
                Buffer.BlockCopy(data, 0, composed, 8, (int)length);
            }
        }
        else if (Class == TduClass.Typed)
        {
            if (metadata == null)
                throw new Exception("Metadata must be provided for types.");

            ParserGuard.EnsureRemoteTypeMetadataDepth(connection, metadata);
            var metadataData = metadata.Compose(connection);


            var len = (ulong)metadataData.Length + length;

            if (len <= 0xFF)
            {
                composed = new byte[2 + len];
                composed[0] = (byte)((byte)Identifier | 0x8);
                composed[1] = (byte)len;
                ContentOffset = (uint)metadataData.Length + (uint)2;

                Buffer.BlockCopy(metadataData, 0, composed, 2, metadataData.Length);
                Buffer.BlockCopy(data, 0, composed, 2 + metadataData.Length, (int)length);
            }
            else if (len <= 0xFF_FF)
            {
                composed = new byte[3 + len];
                composed[0] = (byte)((byte)identifier | 0x10);
                composed[1] = (byte)((len >> 8) & 0xFF);
                composed[2] = (byte)(len & 0xFF);
                ContentOffset = (uint)metadataData.Length + (uint)3;

                Buffer.BlockCopy(metadataData, 0, composed, 3, metadataData.Length);
                Buffer.BlockCopy(data, 0, composed, 3 + metadataData.Length, (int)length);
            }
            else if (len <= 0xFF_FF_FF)
            {
                composed = new byte[4 + len];
                composed[0] = (byte)((byte)identifier | 0x18);
                composed[1] = (byte)((len >> 16) & 0xFF);
                composed[2] = (byte)((len >> 8) & 0xFF);
                composed[3] = (byte)(len & 0xFF);
                ContentOffset = (uint)metadataData.Length + (uint)4;

                Buffer.BlockCopy(metadataData, 0, composed, 4, metadataData.Length);
                Buffer.BlockCopy(data, 0, composed, 4 + metadataData.Length, (int)length);

            }
            else if (len <= 0xFF_FF_FF_FF)
            {
                composed = new byte[5 + len];
                composed[0] = (byte)((byte)identifier | 0x20);
                composed[1] = (byte)((len >> 24) & 0xFF);
                composed[2] = (byte)((len >> 16) & 0xFF);
                composed[3] = (byte)((len >> 8) & 0xFF);
                composed[4] = (byte)(len & 0xFF);
                ContentOffset = (uint)metadataData.Length + (uint)5;

                Buffer.BlockCopy(metadataData, 0, composed, 5, metadataData.Length);
                Buffer.BlockCopy(data, 0, composed, 5 + metadataData.Length, (int)length);
            }
            else if (len <= 0xFF_FF_FF_FF_FF)
            {
                composed = new byte[6 + len];
                composed[0] = (byte)((byte)identifier | 0x28);
                composed[1] = (byte)((len >> 32) & 0xFF);
                composed[2] = (byte)((len >> 24) & 0xFF);
                composed[3] = (byte)((len >> 16) & 0xFF);
                composed[4] = (byte)((len >> 8) & 0xFF);
                composed[5] = (byte)(len & 0xFF);
                ContentOffset = (uint)metadataData.Length + (uint)6;

                Buffer.BlockCopy(metadataData, 0, composed, 6, metadataData.Length);
                Buffer.BlockCopy(data, 0, composed, 6 + metadataData.Length, (int)length);
            }
            else if (len <= 0xFF_FF_FF_FF_FF_FF)
            {
                composed = new byte[7 + len];
                composed[0] = (byte)((byte)identifier | 0x30);
                composed[1] = (byte)((len >> 40) & 0xFF);
                composed[2] = (byte)((len >> 32) & 0xFF);
                composed[3] = (byte)((len >> 24) & 0xFF);
                composed[4] = (byte)((len >> 16) & 0xFF);
                composed[5] = (byte)((len >> 8) & 0xFF);
                composed[6] = (byte)(len & 0xFF);
                ContentOffset = (uint)metadataData.Length + (uint)7;

                Buffer.BlockCopy(metadataData, 0, composed, 7, metadataData.Length);
                Buffer.BlockCopy(data, 0, composed, 7 + metadataData.Length, (int)length);
            }
            else //if (len <= 0xFF_FF_FF_FF_FF_FF_FF)
            {
                composed = new byte[8 + len];
                composed[0] = (byte)((byte)identifier | 0x38);
                composed[1] = (byte)((len >> 48) & 0xFF);
                composed[2] = (byte)((len >> 40) & 0xFF);
                composed[3] = (byte)((len >> 32) & 0xFF);
                composed[4] = (byte)((len >> 24) & 0xFF);
                composed[5] = (byte)((len >> 16) & 0xFF);
                composed[6] = (byte)((len >> 8) & 0xFF);
                composed[7] = (byte)(len & 0xFF);

                ContentOffset = (uint)metadataData.Length + (uint)8;

                Buffer.BlockCopy(metadataData, 0, composed, 8, metadataData.Length);
                Buffer.BlockCopy(data, 0, composed, 8 + metadataData.Length, (int)length);
            }
        }


    }


    /// <summary>
    /// Creates a <see cref="TduIdentifier.Typed"/> TDU with room for
    /// <paramref name="contentLength"/> bytes of content, which the caller writes in place at
    /// <paramref name="contentOffset"/>. This avoids building the content in a separate array
    /// and copying it, which matters when the content is megabytes of tensor elements.
    /// </summary>
    internal static Tdu CreateTyped(Tru metadata, ulong contentLength, EpConnection? connection, out int contentOffset)
    {
        if (metadata == null)
            throw new ArgumentNullException(nameof(metadata));

        ParserGuard.EnsureRemoteTypeMetadataDepth(connection, metadata);
        var metadataData = metadata.Compose(connection);
        var length = (ulong)metadataData.Length + contentLength;

        // The length is written big-endian in the fewest bytes that hold it, as in the constructor.
        var lengthBytes = 1;
        while (lengthBytes < 7 && (length >> (8 * lengthBytes)) != 0)
            lengthBytes++;

        if ((ulong)(1 + lengthBytes) + length > MaximumLength)
            throw new ArgumentOutOfRangeException(nameof(contentLength), "The value is too large for one TDU.");

        var composed = new byte[1 + lengthBytes + (int)length];
        composed[0] = (byte)((byte)TduIdentifier.Typed | (lengthBytes << 3));

        for (var i = 0; i < lengthBytes; i++)
            composed[1 + i] = (byte)(length >> (8 * (lengthBytes - 1 - i)));

        Buffer.BlockCopy(metadataData, 0, composed, 1 + lengthBytes, metadataData.Length);
        contentOffset = 1 + lengthBytes + metadataData.Length;

        return new Tdu
        {
            Identifier = TduIdentifier.Typed,
            Class = TduClass.Typed,
            Metadata = metadata,
            Composed = composed,
            ContentOffset = (uint)contentOffset,
        };
    }

    /// <summary>
    /// Bytes the header of a dynamic or typed TDU takes: the identifier and the length, written
    /// big-endian in the fewest bytes that hold it. An empty TDU is the identifier alone.
    /// </summary>
    internal static int HeaderSize(ulong length)
    {
        if (length == 0)
            return 1;

        var lengthBytes = 1;
        while (lengthBytes < 7 && (length >> (8 * lengthBytes)) != 0)
            lengthBytes++;

        return 1 + lengthBytes;
    }

    /// <summary>Writes the header <see cref="HeaderSize"/> measures and returns its size.</summary>
    internal static int WriteHeader(byte[] target, int offset, TduIdentifier identifier, ulong length)
    {
        var size = HeaderSize(length);
        var lengthBytes = size - 1;

        target[offset] = (byte)((byte)identifier | (lengthBytes << 3));

        for (var i = 0; i < lengthBytes; i++)
            target[offset + 1 + i] = (byte)(length >> (8 * (lengthBytes - 1 - i)));

        return size;
    }

    public readonly bool MatchType(Tdu with)
    {
        if (Identifier != with.Identifier)
            return false;

        if (Class != TduClass.Typed || with.Class != TduClass.Typed)
            return false;

        // Dedicated typed-class values (TypeDef/TRU) carry no metadata. Their identifier
        // completely describes the outer type and is sufficient for continuation encoding.
        if (Identifier != TduIdentifier.Typed)
            return true;

        if (Metadata == null || with.Metadata == null)
            return false;

        if (!Metadata.Match(with.Metadata))
            return false;

        return true;
    }
}
