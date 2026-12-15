// The interop node of docs/file-transfer.md, "Facts for the other libraries": the same class, to
// be added to esiur-ts/interop as FileProbe.cs and put at "sys/files". Tested here from .NET by
// FileProbeIntegrationTests, so the text in the document is code that runs.
using System.Security.Cryptography;
using Esiur.Core;
using Esiur.Data;
using Esiur.Protocol;
using Esiur.Resource;

namespace Esiur.Interop;

// Files as arguments and return values across runtimes (docs/file-transfer.md).
[Resource]
public partial class FileProbe
{
    const int MiB = 1024 * 1024;

    readonly string folder = Path.Combine(Path.GetTempPath(), "esiur-file-probe-" + Guid.NewGuid().ToString("N"));
    string lastError = "";

    public FileProbe() => Directory.CreateDirectory(folder);

    /// <summary>Byte i of a download of n bytes is i % 251.</summary>
    public static byte[] Content(int length)
    {
        var bytes = new byte[length];
        for (var i = 0; i < length; i++)
            bytes[i] = (byte)(i % 251);
        return bytes;
    }

    /// <summary>"sha256 in lower-case hex:length".</summary>
    public static string Describe(Stream stream)
        => $"{Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant()}:{stream.Length}";

    string Store(string name)
    {
        // The name is the peer's: only a plain file name is taken.
        if (name != Path.GetFileName(name) || name.Length == 0)
            throw new ArgumentException("A plain file name is expected.");
        return Path.Combine(folder, name);
    }

    /// <summary>Writes the lease to a file and gives back "sha256:length"; a partial file is deleted.</summary>
    [Export]
    public async AsyncReply<string> Upload(string name, [MaximumBytes(64 * MiB)] TensorLease<byte> content)
    {
        var path = Store(name);

        try
        {
            using (var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.Asynchronous))
                await content.CopyToAsync(file);

            using var written = File.OpenRead(path);
            return Describe(written);
        }
        catch (Exception ex)
        {
            File.Delete(path);
            lastError = ex is AsyncException remote ? remote.Code.ToString() : ex.GetType().Name;
            throw;
        }
    }

    /// <summary>The same with a limit of 1024 bytes.</summary>
    [Export]
    public AsyncReply<string> SmallUpload(string name, [MaximumBytes(1024)] TensorLease<byte> content)
        => Upload(name, content);

    /// <summary>Whether an upload left a file of that name.</summary>
    [Export]
    public bool Exists(string name) => File.Exists(Store(name));

    /// <summary>What the last failed upload failed with ("TransferFailed", ...); "" when none failed.</summary>
    [Export]
    public string LastError() => lastError;

    string Made(int length)
    {
        var path = Path.Combine(folder, $"download-{length}.bin");
        if (!File.Exists(path))
            File.WriteAllBytes(path, Content(length));
        return path;
    }

    /// <summary>A file of <paramref name="length"/> bytes of <see cref="Content"/>, served from disk.</summary>
    [Export]
    public TensorSource Download(int length) => TensorLease.FromFile(Made(length));

    /// <summary>The same file as items of 256 KiB, pulled.</summary>
    [Export]
    public async IAsyncEnumerable<byte[]> DownloadStream(int length, InvocationContext context)
    {
        using var file = new FileStream(Made(length), FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous);

        while (file.Position < file.Length)
        {
            var chunk = new byte[(int)Math.Min(256 * 1024, file.Length - file.Position)];
            var done = 0;
            while (done < chunk.Length)
            {
                var read = await file.ReadAsync(chunk.AsMemory(done), context.CancellationToken);
                if (read == 0)
                    throw new EndOfStreamException();
                done += read;
            }
            yield return chunk;
        }
    }
}
