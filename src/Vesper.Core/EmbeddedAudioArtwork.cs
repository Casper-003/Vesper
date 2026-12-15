using System.Buffers.Binary;
using System.Text;

namespace Vesper.Core;

public sealed record EmbeddedArtworkData(byte[] Bytes, string MimeType, string FileExtension);

/// <summary>
/// Fast, thread-safe, pure-managed reader for embedded cover artwork in common audio containers
/// (MP3 ID3v2 PIC/APIC, FLAC METADATA_BLOCK_PICTURE, M4A/MP4 covr, OGG/Opus Vorbis comments).
/// Returns null on unsupported, coverless, or corrupted inputs so callers can safely fall back.
/// </summary>
public static class EmbeddedAudioArtwork
{
    public const int MaximumBytes = (int)ArtworkDiskCache.MaximumBytes;
    private const int MaxTagBufferBytes = 16 * 1024 * 1024;
    private const int MaxFlacPictureBlockBytes = MaximumBytes + 64 * 1024;
    private const int MaxOggCommentPacketBytes = 16 * 1024 * 1024;
    private const int MaxFramesPerTag = 4096;
    private const int MaxFlacBlocks = 512;
    private const int MaxMp4Boxes = 2048;
    private const int MaxOggPages = 4096;

    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".flac", ".m4a", ".mp4", ".aac", ".ogg", ".opus"
    };

    public static bool IsSupportedExtension(string? pathOrExtension)
    {
        if (string.IsNullOrWhiteSpace(pathOrExtension)) return false;
        string trimmed = pathOrExtension.Trim();
        string ext = trimmed.Contains('.') ? Path.GetExtension(trimmed) : "." + trimmed;
        return SupportedExtensions.Contains(ext);
    }

    public static bool TryDetectImageFormat(ReadOnlySpan<byte> data, out string mimeType, out string fileExtension)
    {
        // JPEG
        if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
        {
            mimeType = "image/jpeg";
            fileExtension = ".jpg";
            return true;
        }
        // PNG
        if (data.Length >= 8
            && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47
            && data[4] == 0x0D && data[5] == 0x0A && data[6] == 0x1A && data[7] == 0x0A)
        {
            mimeType = "image/png";
            fileExtension = ".png";
            return true;
        }
        // WebP (RIFF....WEBP)
        if (data.Length >= 12
            && data[0] == (byte)'R' && data[1] == (byte)'I' && data[2] == (byte)'F' && data[3] == (byte)'F'
            && data[8] == (byte)'W' && data[9] == (byte)'E' && data[10] == (byte)'B' && data[11] == (byte)'P')
        {
            mimeType = "image/webp";
            fileExtension = ".webp";
            return true;
        }

        mimeType = "";
        fileExtension = "";
        return false;
    }

    public static EmbeddedArtworkData? TryReadFromFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            if (!File.Exists(path)) return null;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 16 * 1024, FileOptions.RandomAccess);
            return TryRead(stream, path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
            or ArgumentException or InvalidDataException)
        {
            return null;
        }
    }

    public static Task<EmbeddedArtworkData?> TryReadFromFileAsync(string path, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(path)) return Task.FromResult<EmbeddedArtworkData?>(null);
        return Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            return TryReadFromFile(path);
        }, token);
    }

    public static EmbeddedArtworkData? TryRead(Stream stream, string? pathOrExtension = null)
    {
        if (stream is null || !stream.CanRead || !stream.CanSeek) return null;
        try
        {
            long startPos = stream.Position;
            long remaining = stream.Length - startPos;
            if (remaining < 12) return null;

            Span<byte> magic = stackalloc byte[12];
            if (!ReadExact(stream, magic)) return null;

            // 1. ID3v2 header (MP3, AAC, or ID3-prepended FLAC)
            if (magic[0] == (byte)'I' && magic[1] == (byte)'D' && magic[2] == (byte)'3')
            {
                stream.Position = startPos;
                var id3Art = TryReadId3v2(stream, startPos, out long afterTagPos);
                if (id3Art is not null) return id3Art;

                // Some FLAC files carry a leading ID3v2 tag before the fLaC stream marker.
                if (afterTagPos > startPos && afterTagPos + 8 <= stream.Length)
                {
                    stream.Position = afterTagPos;
                    Span<byte> nextMagic = stackalloc byte[4];
                    if (ReadExact(stream, nextMagic)
                        && nextMagic[0] == (byte)'f' && nextMagic[1] == (byte)'L'
                        && nextMagic[2] == (byte)'a' && nextMagic[3] == (byte)'C')
                    {
                        return TryReadFlac(stream, afterTagPos);
                    }
                }
                return null;
            }

            // 2. Native FLAC
            if (magic[0] == (byte)'f' && magic[1] == (byte)'L' && magic[2] == (byte)'a' && magic[3] == (byte)'C')
            {
                return TryReadFlac(stream, startPos);
            }

            // 3. OGG / Opus
            if (magic[0] == (byte)'O' && magic[1] == (byte)'g' && magic[2] == (byte)'g' && magic[3] == (byte)'S')
            {
                return TryReadOgg(stream, startPos);
            }

            // 4. MP4 / M4A ISOBMFF container
            if (IsIsoBmffHeader(magic))
            {
                return TryReadMp4(stream, startPos);
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or EndOfStreamException or NotSupportedException or ArgumentException or OverflowException)
        {
            return null;
        }
    }

    private static EmbeddedArtworkData? TryReadId3v2(Stream stream, long startPos, out long afterTagPos)
    {
        afterTagPos = startPos;
        stream.Position = startPos;
        Span<byte> header = stackalloc byte[10];
        if (!ReadExact(stream, header)) return null;
        if (header[0] != (byte)'I' || header[1] != (byte)'D' || header[2] != (byte)'3') return null;

        byte major = header[3];
        if (major is not (2 or 3 or 4)) return null;
        byte flags = header[5];
        if (!TryReadSynchsafe32(header.Slice(6, 4), out uint tagSize) || tagSize == 0)
            return null;

        long tagBodyStart = startPos + 10;
        long tagEnd = Math.Min(stream.Length, tagBodyStart + tagSize);
        afterTagPos = tagEnd;
        if (major == 4 && (flags & 0x10) != 0 && afterTagPos + 10 <= stream.Length)
            afterTagPos += 10; // v2.4 footer

        bool tagUnsync = (flags & 0x80) != 0;
        bool hasExtendedHeader = major >= 3 && (flags & 0x40) != 0;

        // In ID3v2.2 and ID3v2.3, header unsynchronisation applies across the entire tag body (including frame headers).
        if (major <= 3 && tagUnsync)
        {
            long rawLen = tagEnd - tagBodyStart;
            if (rawLen <= 0 || rawLen > MaxTagBufferBytes) return null;
            byte[] rawBody = new byte[rawLen];
            if (!ReadExact(stream, rawBody)) return null;
            byte[] decoded = RemoveUnsynchronisation(rawBody);
            using var memory = new MemoryStream(decoded, writable: false);
            return ParseId3v2Frames(memory, 0, decoded.Length, major, tagUnsync: false, hasExtendedHeader);
        }

        return ParseId3v2Frames(stream, tagBodyStart, tagEnd, major, tagUnsync, hasExtendedHeader);
    }

    private static EmbeddedArtworkData? ParseId3v2Frames(
        Stream stream,
        long bodyStart,
        long bodyEnd,
        byte major,
        bool tagUnsync,
        bool hasExtendedHeader)
    {
        stream.Position = bodyStart;

        if (hasExtendedHeader)
        {
            Span<byte> extSizeBytes = stackalloc byte[4];
            if (stream.Position + 4 > bodyEnd || !ReadExact(stream, extSizeBytes)) return null;
            if (major == 3)
            {
                uint extSize = BinaryPrimitives.ReadUInt32BigEndian(extSizeBytes);
                if (extSize > bodyEnd - stream.Position) return null;
                stream.Position += extSize;
            }
            else if (major == 4)
            {
                if (!TryReadSynchsafe32(extSizeBytes, out uint extSize) || extSize < 6) return null;
                long skip = extSize - 4;
                if (skip > bodyEnd - stream.Position) return null;
                stream.Position += skip;
            }
        }

        EmbeddedArtworkData? best = null;
        int bestScore = int.MinValue;
        int headerSize = major == 2 ? 6 : 10;
        Span<byte> frameHeader = stackalloc byte[10];

        for (int frameIndex = 0; frameIndex < MaxFramesPerTag; frameIndex++)
        {
            if (stream.Position + headerSize > bodyEnd) break;
            if (!ReadExact(stream, frameHeader[..headerSize])) break;
            if (frameHeader[0] == 0) break; // Padding reached.

            int idLen = major == 2 ? 3 : 4;
            if (!IsValidFrameId(frameHeader[..idLen])) break;

            long frameSize;
            bool isPicture;
            bool skipFrame = false;
            bool hasGroup = false;
            bool hasDataLength = false;
            bool frameUnsync = false;

            if (major == 2)
            {
                frameSize = ((long)frameHeader[3] << 16) | ((long)frameHeader[4] << 8) | frameHeader[5];
                isPicture = frameHeader[0] == (byte)'P' && frameHeader[1] == (byte)'I' && frameHeader[2] == (byte)'C';
            }
            else
            {
                long payloadStart = stream.Position;
                frameSize = ResolveId3FrameSize(stream, frameHeader.Slice(4, 4), major, payloadStart, bodyEnd);
                isPicture = frameHeader[0] == (byte)'A' && frameHeader[1] == (byte)'P'
                    && frameHeader[2] == (byte)'I' && frameHeader[3] == (byte)'C';

                byte formatFlags = frameHeader[9];
                if (major == 3)
                {
                    if ((formatFlags & 0xC0) != 0) skipFrame = true; // compressed or encrypted
                    hasGroup = (formatFlags & 0x20) != 0;
                }
                else
                {
                    if ((formatFlags & 0x0C) != 0) skipFrame = true; // compressed or encrypted
                    hasGroup = (formatFlags & 0x40) != 0;
                    frameUnsync = tagUnsync || (formatFlags & 0x02) != 0;
                    hasDataLength = (formatFlags & 0x01) != 0;
                }
            }

            if (frameSize <= 0 || frameSize > bodyEnd - stream.Position) break;
            long frameEnd = stream.Position + frameSize;

            if (isPicture && !skipFrame)
            {
                long readLimit = frameUnsync ? (long)MaximumBytes * 2 + 64 * 1024 : (long)MaximumBytes + 64 * 1024;
                if (frameSize <= readLimit)
                {
                    byte[] payload = new byte[frameSize];
                    if (ReadExact(stream, payload))
                    {
                        ReadOnlySpan<byte> effective = payload;
                        int offset = 0;
                        if (hasGroup) offset += 1;
                        if (hasDataLength) offset += 4;
                        if (offset < effective.Length)
                        {
                            effective = effective[offset..];
                            if (frameUnsync)
                                effective = RemoveUnsynchronisation(effective);

                            bool parsed = major == 2
                                ? TryParseId3v22Pic(effective, out byte picType, out var art)
                                : TryParseId3Apic(effective, out picType, out art);

                            if (parsed && art is not null)
                            {
                                int score = PictureTypeScore(picType);
                                if (score > bestScore)
                                {
                                    bestScore = score;
                                    best = art;
                                    if (picType == 3) return best; // Front cover found.
                                }
                            }
                        }
                    }
                }
            }

            stream.Position = frameEnd;
        }

        return best;
    }

    private static long ResolveId3FrameSize(Stream stream, ReadOnlySpan<byte> sizeBytes, byte major, long payloadStart, long bodyEnd)
    {
        uint raw = BinaryPrimitives.ReadUInt32BigEndian(sizeBytes);
        if (major == 3) return raw;

        // ID3v2.4 specifies synchsafe frame sizes, but some non-compliant encoders write plain big-endian UInt32.
        if (!TryReadSynchsafe32(sizeBytes, out uint synch))
            return raw;
        if (synch == raw) return synch;

        long remaining = bodyEnd - payloadStart;
        bool synchFits = synch > 0 && synch <= remaining;
        bool rawFits = raw > 0 && raw <= remaining;
        if (synchFits && !rawFits) return synch;
        if (rawFits && !synchFits) return raw;
        if (!synchFits && !rawFits) return 0;

        // Probe next frame boundary to disambiguate synchsafe vs non-synchsafe.
        if (LooksLikeFrameBoundary(stream, payloadStart + synch, bodyEnd))
        {
            stream.Position = payloadStart;
            return synch;
        }
        if (LooksLikeFrameBoundary(stream, payloadStart + raw, bodyEnd))
        {
            stream.Position = payloadStart;
            return raw;
        }

        stream.Position = payloadStart;
        return synch;
    }

    private static bool LooksLikeFrameBoundary(Stream stream, long position, long bodyEnd)
    {
        if (position == bodyEnd) return true;
        if (position > bodyEnd) return false;
        stream.Position = position;
        int first = stream.ReadByte();
        if (first == 0) return true; // padding
        if (position + 10 > bodyEnd) return false;
        Span<byte> id = stackalloc byte[4];
        id[0] = (byte)first;
        return ReadExact(stream, id[1..]) && IsValidFrameId(id);
    }

    private static bool TryParseId3Apic(ReadOnlySpan<byte> payload, out byte pictureType, out EmbeddedArtworkData? artwork)
    {
        pictureType = 0;
        artwork = null;
        if (payload.Length < 4) return false;

        byte encoding = payload[0];
        if (encoding > 3) return false;

        int mimeEnd = payload[1..].IndexOf((byte)0);
        if (mimeEnd < 0) return false;
        var mimeSpan = payload.Slice(1, mimeEnd);
        // "-->" indicates an external image link rather than embedded bytes.
        if (mimeSpan.Length == 3 && mimeSpan[0] == (byte)'-' && mimeSpan[1] == (byte)'-' && mimeSpan[2] == (byte)'>')
            return false;

        int pos = 1 + mimeEnd + 1;
        if (pos >= payload.Length) return false;
        pictureType = payload[pos++];

        if (!TrySkipId3String(payload, ref pos, encoding)) return false;
        return TryCreateArtwork(payload[pos..], out artwork);
    }

    private static bool TryParseId3v22Pic(ReadOnlySpan<byte> payload, out byte pictureType, out EmbeddedArtworkData? artwork)
    {
        pictureType = 0;
        artwork = null;
        if (payload.Length < 6) return false;

        byte encoding = payload[0];
        if (encoding > 3) return false;

        var format = payload.Slice(1, 3);
        if (format[0] == (byte)'-' && format[1] == (byte)'-' && format[2] == (byte)'>')
            return false;

        pictureType = payload[4];
        int pos = 5;
        if (!TrySkipId3String(payload, ref pos, encoding)) return false;
        return TryCreateArtwork(payload[pos..], out artwork);
    }

    private static bool TrySkipId3String(ReadOnlySpan<byte> data, ref int pos, byte encoding)
    {
        if (pos >= data.Length) return false;
        if (encoding is 1 or 2)
        {
            // UTF-16: two-byte aligned 0x00 0x00 terminator.
            for (int i = pos; i + 1 < data.Length; i += 2)
            {
                if (data[i] == 0 && data[i + 1] == 0)
                {
                    pos = i + 2;
                    return pos < data.Length;
                }
            }
            return false;
        }

        int zero = data[pos..].IndexOf((byte)0);
        if (zero < 0) return false;
        pos += zero + 1;
        return pos < data.Length;
    }

    private static byte[] RemoveUnsynchronisation(ReadOnlySpan<byte> source)
    {
        var output = new byte[source.Length];
        int dst = 0;
        for (int i = 0; i < source.Length; i++)
        {
            byte b = source[i];
            output[dst++] = b;
            if (b == 0xFF && i + 1 < source.Length && source[i + 1] == 0x00)
                i++;
        }
        return dst == output.Length ? output : output[..dst];
    }

    private static EmbeddedArtworkData? TryReadFlac(Stream stream, long startPos)
    {
        stream.Position = startPos + 4;
        Span<byte> blockHeader = stackalloc byte[4];
        EmbeddedArtworkData? best = null;
        int bestScore = int.MinValue;

        for (int block = 0; block < MaxFlacBlocks; block++)
        {
            if (stream.Position + 4 > stream.Length) break;
            if (!ReadExact(stream, blockHeader)) break;

            bool isLast = (blockHeader[0] & 0x80) != 0;
            int blockType = blockHeader[0] & 0x7F;
            if (blockType == 127) break;

            int blockLen = (blockHeader[1] << 16) | (blockHeader[2] << 8) | blockHeader[3];
            if (blockLen < 0 || blockLen > stream.Length - stream.Position) break;
            long nextPos = stream.Position + blockLen;

            if (blockType == 6 && blockLen >= 32 && blockLen <= MaxFlacPictureBlockBytes)
            {
                byte[] blockBytes = new byte[blockLen];
                if (ReadExact(stream, blockBytes)
                    && TryParseFlacPictureBlock(blockBytes, out uint picType, out var art)
                    && art is not null)
                {
                    int score = PictureTypeScore(picType);
                    if (score > bestScore)
                    {
                        bestScore = score;
                        best = art;
                        if (picType == 3) return best;
                    }
                }
            }

            if (isLast) break;
            stream.Position = nextPos;
        }

        return best;
    }

    internal static bool TryParseFlacPictureBlock(ReadOnlySpan<byte> block, out uint pictureType, out EmbeddedArtworkData? artwork)
    {
        pictureType = 0;
        artwork = null;
        if (block.Length < 32) return false;

        int pos = 0;
        pictureType = BinaryPrimitives.ReadUInt32BigEndian(block.Slice(pos, 4));
        pos += 4;

        uint mimeLen = BinaryPrimitives.ReadUInt32BigEndian(block.Slice(pos, 4));
        pos += 4;
        if (mimeLen > (uint)(block.Length - pos)) return false;
        var mimeSpan = block.Slice(pos, (int)mimeLen);
        if (mimeSpan.Length == 3 && mimeSpan[0] == (byte)'-' && mimeSpan[1] == (byte)'-' && mimeSpan[2] == (byte)'>')
            return false;
        pos += (int)mimeLen;

        if (block.Length - pos < 4) return false;
        uint descLen = BinaryPrimitives.ReadUInt32BigEndian(block.Slice(pos, 4));
        pos += 4;
        if (descLen > (uint)(block.Length - pos)) return false;
        pos += (int)descLen;

        // width (4), height (4), color depth (4), indexed colors (4), data length (4) = 20 bytes
        if (block.Length - pos < 20) return false;
        pos += 16;
        uint dataLen = BinaryPrimitives.ReadUInt32BigEndian(block.Slice(pos, 4));
        pos += 4;
        if (dataLen == 0 || dataLen > MaximumBytes || dataLen > (uint)(block.Length - pos))
            return false;

        return TryCreateArtwork(block.Slice(pos, (int)dataLen), out artwork);
    }

    private static EmbeddedArtworkData? TryReadMp4(Stream stream, long startPos)
    {
        int boxBudget = MaxMp4Boxes;
        long fileEnd = stream.Length;
        long pos = startPos;

        while (pos < fileEnd && boxBudget-- > 0)
        {
            if (!TryReadMp4Box(stream, pos, fileEnd, out long contentStart, out long boxEnd, out uint boxType))
                break;

            if (boxType == FourCc("moov"))
            {
                var found = SearchMp4Moov(stream, contentStart, boxEnd, ref boxBudget);
                if (found is not null) return found;
            }

            pos = boxEnd;
        }

        return null;
    }

    private static EmbeddedArtworkData? SearchMp4Moov(Stream stream, long start, long end, ref int boxBudget)
    {
        long pos = start;
        while (pos < end && boxBudget-- > 0)
        {
            if (!TryReadMp4Box(stream, pos, end, out long contentStart, out long boxEnd, out uint boxType))
                break;

            if (boxType == FourCc("udta"))
            {
                var found = SearchMp4Udta(stream, contentStart, boxEnd, ref boxBudget);
                if (found is not null) return found;
            }
            else if (boxType == FourCc("meta"))
            {
                var found = SearchMp4Meta(stream, contentStart, boxEnd, ref boxBudget);
                if (found is not null) return found;
            }

            pos = boxEnd;
        }
        return null;
    }

    private static EmbeddedArtworkData? SearchMp4Udta(Stream stream, long start, long end, ref int boxBudget)
    {
        long pos = start;
        while (pos < end && boxBudget-- > 0)
        {
            if (!TryReadMp4Box(stream, pos, end, out long contentStart, out long boxEnd, out uint boxType))
                break;

            if (boxType == FourCc("meta"))
            {
                var found = SearchMp4Meta(stream, contentStart, boxEnd, ref boxBudget);
                if (found is not null) return found;
            }

            pos = boxEnd;
        }
        return null;
    }

    private static EmbeddedArtworkData? SearchMp4Meta(Stream stream, long start, long end, ref int boxBudget)
    {
        if (end - start < 8) return null;

        // Standard ISO/Apple meta box is a FullBox with 4 bytes (version + flags) before child atoms;
        // tolerate non-standard encoders that omit those 4 bytes.
        long childStart = start + 4;
        stream.Position = start;
        Span<byte> probe = stackalloc byte[8];
        if (ReadExact(stream, probe))
        {
            uint directSize = BinaryPrimitives.ReadUInt32BigEndian(probe[..4]);
            uint directType = BinaryPrimitives.ReadUInt32BigEndian(probe[4..8]);
            if (directSize >= 8 && directSize <= end - start
                && (directType == FourCc("hdlr") || directType == FourCc("ilst")
                    || directType == FourCc("keys") || directType == FourCc("free")))
            {
                childStart = start;
            }
        }

        long pos = childStart;
        while (pos < end && boxBudget-- > 0)
        {
            if (!TryReadMp4Box(stream, pos, end, out long contentStart, out long boxEnd, out uint boxType))
                break;

            if (boxType == FourCc("ilst"))
            {
                var found = SearchMp4Ilst(stream, contentStart, boxEnd, ref boxBudget);
                if (found is not null) return found;
            }

            pos = boxEnd;
        }
        return null;
    }

    private static EmbeddedArtworkData? SearchMp4Ilst(Stream stream, long start, long end, ref int boxBudget)
    {
        long pos = start;
        while (pos < end && boxBudget-- > 0)
        {
            if (!TryReadMp4Box(stream, pos, end, out long contentStart, out long boxEnd, out uint boxType))
                break;

            if (boxType == FourCc("covr"))
            {
                var found = ReadMp4Covr(stream, contentStart, boxEnd, ref boxBudget);
                if (found is not null) return found;
            }

            pos = boxEnd;
        }
        return null;
    }

    private static EmbeddedArtworkData? ReadMp4Covr(Stream stream, long start, long end, ref int boxBudget)
    {
        long pos = start;
        while (pos < end && boxBudget-- > 0)
        {
            if (!TryReadMp4Box(stream, pos, end, out long contentStart, out long boxEnd, out uint boxType))
                break;

            if (boxType == FourCc("data"))
            {
                long dataPayloadLen = boxEnd - contentStart;
                // Apple 'data' atom: 4-byte type indicator + 4-byte locale + image bytes.
                if (dataPayloadLen > 8 && dataPayloadLen - 8 <= MaximumBytes)
                {
                    int imageLen = (int)(dataPayloadLen - 8);
                    stream.Position = contentStart + 8;
                    byte[] imageBytes = new byte[imageLen];
                    if (ReadExact(stream, imageBytes) && TryCreateArtwork(imageBytes, out var art) && art is not null)
                        return art;
                }
            }

            pos = boxEnd;
        }
        return null;
    }

    private static bool TryReadMp4Box(
        Stream stream,
        long boxStart,
        long containerEnd,
        out long contentStart,
        out long boxEnd,
        out uint boxType)
    {
        contentStart = 0;
        boxEnd = 0;
        boxType = 0;
        if (boxStart < 0 || containerEnd - boxStart < 8) return false;

        stream.Position = boxStart;
        Span<byte> header = stackalloc byte[8];
        if (!ReadExact(stream, header)) return false;

        uint size32 = BinaryPrimitives.ReadUInt32BigEndian(header[..4]);
        boxType = BinaryPrimitives.ReadUInt32BigEndian(header[4..8]);

        long headerLen = 8;
        long boxSize;
        if (size32 == 1)
        {
            if (containerEnd - boxStart < 16) return false;
            Span<byte> extSize = stackalloc byte[8];
            if (!ReadExact(stream, extSize)) return false;
            ulong size64 = BinaryPrimitives.ReadUInt64BigEndian(extSize);
            if (size64 < 16 || size64 > (ulong)(containerEnd - boxStart)) return false;
            headerLen = 16;
            boxSize = (long)size64;
        }
        else if (size32 == 0)
        {
            boxSize = containerEnd - boxStart;
        }
        else
        {
            if (size32 < 8 || size32 > containerEnd - boxStart) return false;
            boxSize = size32;
        }

        contentStart = boxStart + headerLen;
        boxEnd = boxStart + boxSize;
        return boxEnd > boxStart && boxEnd <= containerEnd;
    }

    private static EmbeddedArtworkData? TryReadOgg(Stream stream, long startPos)
    {
        stream.Position = startPos;
        Span<byte> pageHeader = stackalloc byte[27];
        Span<byte> segmentTable = stackalloc byte[255];

        uint? targetSerial = null;
        bool isOpus = false;
        int packetIndex = 0;
        using var currentPacket = new MemoryStream();
        byte[]? commentPacket = null;

        for (int page = 0; page < MaxOggPages; page++)
        {
            if (stream.Position + 27 > stream.Length) break;
            if (!ReadExact(stream, pageHeader)) break;
            if (pageHeader[0] != (byte)'O' || pageHeader[1] != (byte)'g'
                || pageHeader[2] != (byte)'g' || pageHeader[3] != (byte)'S')
                break;
            if (pageHeader[4] != 0) break;

            byte headerType = pageHeader[5];
            uint serial = BinaryPrimitives.ReadUInt32LittleEndian(pageHeader.Slice(14, 4));
            int segCount = pageHeader[26];
            if (stream.Position + segCount > stream.Length) break;
            if (segCount > 0 && !ReadExact(stream, segmentTable[..segCount])) break;

            int pagePayloadBytes = 0;
            for (int i = 0; i < segCount; i++) pagePayloadBytes += segmentTable[i];
            if (pagePayloadBytes > stream.Length - stream.Position) break;
            long nextPagePos = stream.Position + pagePayloadBytes;

            if (targetSerial is null)
            {
                if ((headerType & 0x02) == 0 || segCount == 0)
                {
                    stream.Position = nextPagePos;
                    continue;
                }

                // Inspect BOS packet header to identify Vorbis or Opus audio stream.
                int firstPacketLen = 0;
                int seg = 0;
                while (seg < segCount)
                {
                    firstPacketLen += segmentTable[seg];
                    if (segmentTable[seg++] < 255) break;
                }

                if (firstPacketLen >= 8 && firstPacketLen <= 256)
                {
                    byte[] bos = new byte[firstPacketLen];
                    if (!ReadExact(stream, bos)) break;
                    if (bos.Length >= 7 && bos[0] == 0x01
                        && bos[1] == (byte)'v' && bos[2] == (byte)'o' && bos[3] == (byte)'r'
                        && bos[4] == (byte)'b' && bos[5] == (byte)'i' && bos[6] == (byte)'s')
                    {
                        targetSerial = serial;
                        isOpus = false;
                        packetIndex = 1;
                    }
                    else if (bos.Length >= 8
                        && bos[0] == (byte)'O' && bos[1] == (byte)'p' && bos[2] == (byte)'u' && bos[3] == (byte)'s'
                        && bos[4] == (byte)'H' && bos[5] == (byte)'e' && bos[6] == (byte)'a' && bos[7] == (byte)'d')
                    {
                        targetSerial = serial;
                        isOpus = true;
                        packetIndex = 1;
                    }

                    // Handle rare case where comment packet starts on the same BOS page.
                    if (targetSerial == serial && seg < segCount)
                    {
                        for (; seg < segCount; seg++)
                        {
                            int segLen = segmentTable[seg];
                            if (currentPacket.Length + segLen > MaxOggCommentPacketBytes) return null;
                            if (!CopyExact(stream, currentPacket, segLen)) return null;
                            if (segLen < 255)
                            {
                                commentPacket = currentPacket.ToArray();
                                break;
                            }
                        }
                        if (commentPacket is not null) break;
                    }
                }

                stream.Position = nextPagePos;
                continue;
            }

            if (serial != targetSerial.Value)
            {
                stream.Position = nextPagePos;
                continue;
            }

            if (packetIndex == 1)
            {
                for (int seg = 0; seg < segCount; seg++)
                {
                    int segLen = segmentTable[seg];
                    if (currentPacket.Length + segLen > MaxOggCommentPacketBytes) return null;
                    if (!CopyExact(stream, currentPacket, segLen)) return null;
                    if (segLen < 255)
                    {
                        commentPacket = currentPacket.ToArray();
                        packetIndex++;
                        break;
                    }
                }
                if (commentPacket is not null) break;
            }

            if ((headerType & 0x04) != 0) break; // EOS
            stream.Position = nextPagePos;
        }

        if (commentPacket is null) return null;
        return ParseOggCommentPacket(commentPacket, isOpus);
    }

    private static EmbeddedArtworkData? ParseOggCommentPacket(ReadOnlySpan<byte> packet, bool isOpus)
    {
        int pos;
        if (isOpus)
        {
            if (packet.Length < 16
                || packet[0] != (byte)'O' || packet[1] != (byte)'p' || packet[2] != (byte)'u' || packet[3] != (byte)'s'
                || packet[4] != (byte)'T' || packet[5] != (byte)'a' || packet[6] != (byte)'g' || packet[7] != (byte)'s')
                return null;
            pos = 8;
        }
        else
        {
            if (packet.Length < 15
                || packet[0] != 0x03 || packet[1] != (byte)'v' || packet[2] != (byte)'o' || packet[3] != (byte)'r'
                || packet[4] != (byte)'b' || packet[5] != (byte)'i' || packet[6] != (byte)'s')
                return null;
            pos = 7;
        }

        uint vendorLen = BinaryPrimitives.ReadUInt32LittleEndian(packet.Slice(pos, 4));
        pos += 4;
        if (vendorLen > (uint)(packet.Length - pos)) return null;
        pos += (int)vendorLen;

        if (packet.Length - pos < 4) return null;
        uint commentCount = BinaryPrimitives.ReadUInt32LittleEndian(packet.Slice(pos, 4));
        pos += 4;
        uint maxPossible = (uint)((packet.Length - pos) / 4);
        if (commentCount > maxPossible) commentCount = maxPossible;

        ReadOnlySpan<byte> picturePrefix = "METADATA_BLOCK_PICTURE="u8;
        ReadOnlySpan<byte> legacyCoverPrefix = "COVERART="u8;

        EmbeddedArtworkData? best = null;
        int bestScore = int.MinValue;

        for (uint i = 0; i < commentCount; i++)
        {
            if (packet.Length - pos < 4) break;
            uint commentLen = BinaryPrimitives.ReadUInt32LittleEndian(packet.Slice(pos, 4));
            pos += 4;
            if (commentLen > (uint)(packet.Length - pos)) break;

            var entry = packet.Slice(pos, (int)commentLen);
            pos += (int)commentLen;

            if (StartsWithAsciiIgnoreCase(entry, picturePrefix))
            {
                var base64Span = entry[picturePrefix.Length..];
                if (TryDecodeBase64(base64Span, MaxFlacPictureBlockBytes, out byte[]? decoded)
                    && decoded is not null
                    && TryParseFlacPictureBlock(decoded, out uint picType, out var art)
                    && art is not null)
                {
                    int score = PictureTypeScore(picType);
                    if (score > bestScore)
                    {
                        bestScore = score;
                        best = art;
                        if (picType == 3) return best;
                    }
                }
            }
            else if (bestScore < 5 && StartsWithAsciiIgnoreCase(entry, legacyCoverPrefix))
            {
                var base64Span = entry[legacyCoverPrefix.Length..];
                if (TryDecodeBase64(base64Span, MaximumBytes, out byte[]? decoded)
                    && decoded is not null
                    && TryCreateArtwork(decoded, out var art)
                    && art is not null)
                {
                    bestScore = 5;
                    best = art;
                }
            }
        }

        return best;
    }

    private static bool TryDecodeBase64(ReadOnlySpan<byte> utf8Base64, int maxDecodedBytes, out byte[]? decoded)
    {
        decoded = null;
        if (utf8Base64.IsEmpty) return false;
        // Base64 expands 3 bytes into 4 chars; guard before decoding.
        long estimatedMax = ((long)utf8Base64.Length / 4 + 1) * 3;
        if (estimatedMax > (long)maxDecodedBytes + 4096) return false;

        try
        {
            string text = Encoding.ASCII.GetString(utf8Base64);
            byte[] bytes = Convert.FromBase64String(text);
            if (bytes.Length == 0 || bytes.Length > maxDecodedBytes) return false;
            decoded = bytes;
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static bool TryCreateArtwork(ReadOnlySpan<byte> imageBytes, out EmbeddedArtworkData? artwork)
    {
        artwork = null;
        if (imageBytes.Length == 0 || imageBytes.Length > MaximumBytes) return false;
        if (!TryDetectImageFormat(imageBytes, out string mime, out string ext)) return false;
        artwork = new EmbeddedArtworkData(imageBytes.ToArray(), mime, ext);
        return true;
    }

    private static int PictureTypeScore(uint pictureType) => pictureType switch
    {
        3 => 100, // Front Cover
        0 => 50,  // Other
        1 or 2 => 10, // Small file icons
        _ => 25
    };

    private static bool IsIsoBmffHeader(ReadOnlySpan<byte> magic)
    {
        uint type = BinaryPrimitives.ReadUInt32BigEndian(magic.Slice(4, 4));
        return type == FourCc("ftyp") || type == FourCc("moov") || type == FourCc("mdat")
            || type == FourCc("free") || type == FourCc("wide") || type == FourCc("skip");
    }

    private static uint FourCc(string code) =>
        ((uint)code[0] << 24) | ((uint)code[1] << 16) | ((uint)code[2] << 8) | code[3];

    private static bool TryReadSynchsafe32(ReadOnlySpan<byte> bytes, out uint value)
    {
        value = 0;
        if (bytes.Length < 4) return false;
        if ((bytes[0] & 0x80) != 0 || (bytes[1] & 0x80) != 0
            || (bytes[2] & 0x80) != 0 || (bytes[3] & 0x80) != 0)
            return false;
        value = ((uint)bytes[0] << 21) | ((uint)bytes[1] << 14) | ((uint)bytes[2] << 7) | bytes[3];
        return true;
    }

    private static bool IsValidFrameId(ReadOnlySpan<byte> id)
    {
        foreach (byte b in id)
        {
            bool ok = (b >= (byte)'A' && b <= (byte)'Z') || (b >= (byte)'0' && b <= (byte)'9');
            if (!ok) return false;
        }
        return true;
    }

    private static bool StartsWithAsciiIgnoreCase(ReadOnlySpan<byte> value, ReadOnlySpan<byte> prefix)
    {
        if (value.Length < prefix.Length) return false;
        for (int i = 0; i < prefix.Length; i++)
        {
            byte a = value[i];
            byte b = prefix[i];
            if (a == b) continue;
            if (a >= (byte)'a' && a <= (byte)'z') a = (byte)(a - 32);
            if (b >= (byte)'a' && b <= (byte)'z') b = (byte)(b - 32);
            if (a != b) return false;
        }
        return true;
    }

    private static bool ReadExact(Stream stream, Span<byte> buffer)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int read = stream.Read(buffer[total..]);
            if (read <= 0) return false;
            total += read;
        }
        return true;
    }

    private static bool CopyExact(Stream source, Stream destination, int count)
    {
        if (count == 0) return true;
        Span<byte> scratch = stackalloc byte[255];
        int remaining = count;
        while (remaining > 0)
        {
            int chunk = Math.Min(remaining, scratch.Length);
            if (!ReadExact(source, scratch[..chunk])) return false;
            destination.Write(scratch[..chunk]);
            remaining -= chunk;
        }
        return true;
    }
}
