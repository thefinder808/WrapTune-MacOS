using System.Buffers.Binary;
using System.Reflection.PortableExecutable;
using System.Text;

namespace WrapTuneMacOS.Packaging;

/// <summary>The tool an .exe installer was built with, which decides its silent switches.</summary>
public enum InstallerFormat { Unknown, Inno, Nsis, Burn }

/// <summary>
/// Recognizes the common installer builders from the .exe itself: WiX Burn by its
/// <c>.wixburn</c> section, Inno Setup and NSIS by the identity they write into the
/// application manifest. Only the installer's own manifest counts, so an installer
/// that merely carries another one inside it isn't mistaken for it.
/// </summary>
public static class InstallerFormatReader
{
    private const int ManifestResourceType = 24;
    private const int MaxManifestBytes = 1024 * 1024;

    public static InstallerFormat Read(string exePath)
    {
        try
        {
            using var file = File.OpenRead(exePath);
            using var pe = new PEReader(file);
            var headers = pe.PEHeaders;
            if (headers.SectionHeaders.Any(s => s.Name == ".wixburn")) return InstallerFormat.Burn;

            var manifest = ReadManifest(file, headers);
            if (manifest.Contains("JR.Inno.Setup", StringComparison.OrdinalIgnoreCase)) return InstallerFormat.Inno;
            if (manifest.Contains("Nullsoft.NSIS", StringComparison.OrdinalIgnoreCase)) return InstallerFormat.Nsis;
        }
        catch (Exception ex) when (ex is BadImageFormatException or IOException or UnauthorizedAccessException
                                       or OverflowException or ArgumentException)
        {
            // Not a Windows program we can read: say "unknown" rather than fail the run.
        }
        return InstallerFormat.Unknown;
    }

    /// <summary>Walks the resource tree (type, then name, then language) to the manifest.
    /// Read from the file piece by piece: the resources of an installer can be huge.</summary>
    private static string ReadManifest(FileStream file, PEHeaders headers)
    {
        if (headers.PEHeader is not { } pe || pe.ResourceTableDirectory.Size == 0) return "";
        int root = FileOffset(headers, pe.ResourceTableDirectory.RelativeVirtualAddress);

        int? entry = Child(file, root, 0, ManifestResourceType);
        for (int level = 0; level < 2 && entry is { } directory; level++)
            entry = directory < 0 ? Child(file, root, directory & int.MaxValue, null) : null;
        if (entry is not { } leaf || leaf < 0) return "";

        var data = ReadAt(file, (long)root + leaf, 8);
        int size = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(4));
        if (size is <= 0 or > MaxManifestBytes) return "";
        var bytes = ReadAt(file, FileOffset(headers, BinaryPrimitives.ReadInt32LittleEndian(data)), size);
        return bytes is [0xFF, 0xFE, ..] ? Encoding.Unicode.GetString(bytes) : Encoding.UTF8.GetString(bytes);
    }

    /// <summary>The offset stored for entry <paramref name="id"/> of a resource directory, or
    /// for its first entry. Negative (top bit set) means another directory.</summary>
    private static int? Child(FileStream file, int root, int directory, int? id)
    {
        var header = ReadAt(file, (long)root + directory, 16);
        int count = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(12))
                    + BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(14));
        var entries = ReadAt(file, (long)root + directory + 16, count * 8);
        for (int i = 0; i < count; i++)
            if (id is null || BinaryPrimitives.ReadInt32LittleEndian(entries.AsSpan(i * 8)) == id)
                return BinaryPrimitives.ReadInt32LittleEndian(entries.AsSpan(i * 8 + 4));
        return null;
    }

    private static int FileOffset(PEHeaders headers, int rva)
    {
        int index = headers.GetContainingSectionIndex(rva);
        if (index < 0) throw new BadImageFormatException("Address outside every section.");
        var section = headers.SectionHeaders[index];
        return checked(rva - section.VirtualAddress + section.PointerToRawData);
    }

    private static byte[] ReadAt(FileStream file, long offset, int count)
    {
        var buffer = new byte[count];
        file.Position = offset;
        file.ReadExactly(buffer);
        return buffer;
    }
}
