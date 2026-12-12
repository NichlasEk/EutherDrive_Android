using System.Buffers.Binary;
using System.Text;

namespace EutherEmotion.Core.Loader;

public sealed record Ps2DiscInfo(
    string Path,
    string BootElfPath,
    string VolumeId,
    string VideoMode,
    uint TotalSectors,
    int SectorSize,
    bool IsDvd);

/// <summary>
/// Streaming ISO9660 reader for PS2 CD/DVD disc images (.iso / .bin).
/// Auto-detects 2048-byte (ISO) and 2352-byte (Mode2/2352 CD) sector formats,
/// parses SYSTEM.CNF, and reads both raw sectors (for IOP CDVD) and files (for fast-boot).
/// </summary>
public sealed class Iso9660Disc : IDisposable
{
    private readonly FileStream _stream;
    private readonly int _sectorSize;
    private readonly int _dataOffset;
    private readonly uint _rootLba;
    private readonly uint _rootSize;
    private bool _disposed;

    public Ps2DiscInfo Info { get; }

    private Iso9660Disc(FileStream stream, int sectorSize, int dataOffset, uint rootLba, uint rootSize, Ps2DiscInfo info)
    {
        _stream = stream;
        _sectorSize = sectorSize;
        _dataOffset = dataOffset;
        _rootLba = rootLba;
        _rootSize = rootSize;
        Info = info;
    }

    public uint Layer1Start { get; private init; }

    public static Iso9660Disc Open(string path)
    {
        var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            // Detect sector geometry by checking for "CD001" at PVD (sector 16)
            int sectorSize = 2048;
            int dataOffset = 0;
            byte[] pvd = new byte[2048];

            if (!TryReadPvd(fs, 2048, 0, pvd))
            {
                if (TryReadPvd(fs, 2352, 24, pvd))
                {
                    sectorSize = 2352;
                    dataOffset = 24;
                }
                else if (TryReadPvd(fs, 2352, 16, pvd))
                {
                    sectorSize = 2352;
                    dataOffset = 16;
                }
                else
                {
                    throw new InvalidDataException($"'{path}' is not a valid ISO9660 PS2 disc image.");
                }
            }

            string volumeId = Encoding.ASCII.GetString(pvd, 40, 32).Trim();
            uint totalSectors = (uint)(fs.Length / sectorSize);
            bool isDvd = fs.Length > 700L * 1024 * 1024;

            // Root directory record at PVD offset 156
            uint rootLba = BinaryPrimitives.ReadUInt32LittleEndian(pvd.AsSpan(156 + 2, 4));
            uint rootSize = BinaryPrimitives.ReadUInt32LittleEndian(pvd.AsSpan(156 + 10, 4));

            var tempDisc = new Iso9660Disc(fs, sectorSize, dataOffset, rootLba, rootSize,
                new Ps2DiscInfo(path, "", volumeId, "NTSC", totalSectors, sectorSize, isDvd));

            string bootElf = "";
            string vmode = "NTSC";
            if (tempDisc.TryReadFile("SYSTEM.CNF", out byte[]? sysCnf) && sysCnf != null)
            {
                string text = Encoding.ASCII.GetString(sysCnf);
                foreach (string rawLine in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string line = rawLine.Trim();
                    if (line.StartsWith("BOOT2", StringComparison.OrdinalIgnoreCase))
                    {
                        int eq = line.IndexOf('=');
                        if (eq >= 0)
                        {
                            bootElf = line[(eq + 1)..].Trim();
                            if (bootElf.StartsWith("cdrom0:", StringComparison.OrdinalIgnoreCase))
                                bootElf = bootElf["cdrom0:".Length..];
                            bootElf = bootElf.TrimStart('\\', '/');
                        }
                    }
                    else if (line.StartsWith("VMODE", StringComparison.OrdinalIgnoreCase))
                    {
                        int eq = line.IndexOf('=');
                        if (eq >= 0)
                            vmode = line[(eq + 1)..].Trim();
                    }
                }
            }

            var finalInfo = new Ps2DiscInfo(path, bootElf, volumeId, vmode, totalSectors, sectorSize, isDvd);
            // The second volume descriptor is at the layer boundary in a PS2 DVD9 ISO.
            uint layer1 = 0;
            uint volumeSize = BinaryPrimitives.ReadUInt32LittleEndian(pvd.AsSpan(80));
            if (isDvd && sectorSize == 2048 && volumeSize > 16 && volumeSize < totalSectors &&
                TryReadPvd(fs, sectorSize, dataOffset, pvd, volumeSize))
                layer1 = volumeSize;
            return new Iso9660Disc(fs, sectorSize, dataOffset, rootLba, rootSize, finalInfo)
            {
                Layer1Start = layer1
            };
        }
        catch
        {
            fs.Dispose();
            throw;
        }
    }

    private static bool TryReadPvd(FileStream fs, int sectorSize, int dataOffset, byte[] pvd, uint lsn = 16)
    {
        long offset = (long)lsn * sectorSize + dataOffset;
        if (offset + 2048 > fs.Length) return false;
        fs.Seek(offset, SeekOrigin.Begin);
        int read = fs.Read(pvd, 0, 2048);
        return read == 2048 && pvd[0] == 1 &&
               pvd[1] == (byte)'C' && pvd[2] == (byte)'D' &&
               pvd[3] == (byte)'0' && pvd[4] == (byte)'0' && pvd[5] == (byte)'1';
    }

    internal void WriteDvdToc(Span<byte> dest)
    {
        dest[..2048].Clear();
        bool dual = Layer1Start != 0;
        // DVD physical format information. Use parallel track path for two volumes.
        BinaryPrimitives.WriteUInt32BigEndian(dest, dual ? 0x2402f200u : 0x0402f200u);
        BinaryPrimitives.WriteUInt16BigEndian(dest[4..], dual ? (ushort)0x4195 : (ushort)0x8672);
        BinaryPrimitives.WriteUInt32BigEndian(dest[12..], dual ? 0x01022110u : 0x01020100u);
        BinaryPrimitives.WriteUInt32BigEndian(dest[16..], 0x30000);
        BinaryPrimitives.WriteUInt32BigEndian(dest[20..], 0x30000 + (dual ? Layer1Start : Info.TotalSectors) - 1);
    }

    public bool ReadSector(uint lsn, Span<byte> destination2048) =>
        ReadSectorWithSize(lsn, 2048, destination2048);

    public bool ReadSectorWithSize(uint lsn, int requestedBytes, Span<byte> dest)
    {
        if (dest.Length < requestedBytes || lsn >= Info.TotalSectors)
            return false;

        // ReadDVD transfers a 12-byte prefix and four trailing EDC bytes.
        if (requestedBytes == 2064)
        {
            var sector = dest[..2064];
            sector.Clear();
            uint address = Layer1Start != 0 && lsn >= Layer1Start
                ? 0x21030000u + (lsn - Layer1Start)
                : 0x20030000u + lsn;
            BinaryPrimitives.WriteUInt32BigEndian(sector, address);
            return ReadSector(lsn, sector.Slice(12, 2048));
        }

        // A cooked CD image omits the Mode 2 Form 1 framing. CDVD clients
        // asking for 2340/2352 bytes still expect the payload after the header.
        if (_sectorSize == 2048 && !Info.IsDvd && requestedBytes is 2328 or 2340 or 2352)
        {
            Span<byte> sector = dest[..requestedBytes];
            sector.Clear(); // Original XA metadata and EDC/ECC are unavailable.
            int prefix = requestedBytes - 2328;
            if (prefix != 0)
            {
                if (prefix == 24) sector.Slice(1, 10).Fill(0xFF);
                Span<byte> header = sector.Slice(prefix - 12, 12);
                uint frame = lsn + 150;
                static byte Bcd(uint n) => (byte)((n / 10 << 4) | (n % 10));
                header[0] = Bcd(frame / 4500);
                header[1] = Bcd(frame / 75 % 60);
                header[2] = Bcd(frame % 75);
                header[3] = 2;
                header[6] = header[10] = 8; // Data, duplicated XA subheader
            }
            return ReadSector(lsn, sector.Slice(prefix, 2048));
        }

        int offsetInSector;
        if (_sectorSize == 2352)
        {
            offsetInSector = requestedBytes switch
            {
                2352 => 0,
                2340 => 12,
                2328 => 24,
                _ => _dataOffset
            };
        }
        else
        {
            offsetInSector = 0;
        }

        int copyBytes = Math.Min(requestedBytes, _sectorSize - offsetInSector);
        long offset = (long)lsn * _sectorSize + offsetInSector;
        _stream.Seek(offset, SeekOrigin.Begin);
        int read = 0;
        while (read < copyBytes)
        {
            int n = _stream.Read(dest.Slice(read, copyBytes - read));
            if (n <= 0) break;
            read += n;
        }
        if (read < requestedBytes)
            dest.Slice(read, requestedBytes - read).Clear();
        return read == copyBytes;
    }

    public bool TryReadFile(string isoPath, out byte[]? data)
    {
        data = null;
        string clean = isoPath.Trim().TrimStart('\\', '/');
        int semi = clean.IndexOf(';');
        if (semi >= 0) clean = clean[..semi];

        string[] parts = clean.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
        uint dirLba = _rootLba;
        uint dirSize = _rootSize;

        for (int p = 0; p < parts.Length; p++)
        {
            bool isLast = p == parts.Length - 1;
            if (!FindEntry(dirLba, dirSize, parts[p], out uint entryLba, out uint entrySize, out bool isDir))
                return false;

            if (isLast)
            {
                if (isDir) return false;
                data = ReadExtent(entryLba, entrySize);
                return true;
            }

            if (!isDir) return false;
            dirLba = entryLba;
            dirSize = entrySize;
        }

        return false;
    }

    private bool FindEntry(uint dirLba, uint dirSize, string targetName, out uint lba, out uint size, out bool isDir)
    {
        lba = 0;
        size = 0;
        isDir = false;

        byte[] dirData = ReadExtent(dirLba, dirSize);
        int pos = 0;
        while (pos < dirData.Length)
        {
            byte recLen = dirData[pos];
            if (recLen == 0)
            {
                // Advance to next 2048-byte sector boundary
                pos = ((pos / 2048) + 1) * 2048;
                continue;
            }
            if (pos + recLen > dirData.Length) break;

            byte nameLen = dirData[pos + 32];
            if (nameLen > 0 && pos + 33 + nameLen <= dirData.Length)
            {
                string name = Encoding.ASCII.GetString(dirData, pos + 33, nameLen);
                int semi = name.IndexOf(';');
                if (semi >= 0) name = name[..semi];

                if (name.Equals(targetName, StringComparison.OrdinalIgnoreCase))
                {
                    lba = BinaryPrimitives.ReadUInt32LittleEndian(dirData.AsSpan(pos + 2, 4));
                    size = BinaryPrimitives.ReadUInt32LittleEndian(dirData.AsSpan(pos + 10, 4));
                    isDir = (dirData[pos + 25] & 2) != 0;
                    return true;
                }
            }

            pos += recLen;
        }

        return false;
    }

    private byte[] ReadExtent(uint startLba, uint byteLength)
    {
        byte[] result = new byte[byteLength];
        byte[] sector = new byte[2048];
        uint remaining = byteLength;
        uint lba = startLba;
        int dst = 0;

        while (remaining > 0)
        {
            if (!ReadSector(lba, sector))
                break;
            int toCopy = (int)Math.Min(remaining, 2048u);
            Buffer.BlockCopy(sector, 0, result, dst, toCopy);
            dst += toCopy;
            remaining -= (uint)toCopy;
            lba++;
        }

        return result;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _stream.Dispose();
    }
}
