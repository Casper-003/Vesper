using System.Buffers.Binary;
using System.Text;
using Vesper.Core;

internal static class EmbeddedAudioArtworkChecks
{
    private static readonly byte[] SampleJpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01, 0xFF, 0xD9];
    private static readonly byte[] SamplePng = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52];
    private static readonly byte[] SampleWebP = [(byte)'R', (byte)'I', (byte)'F', (byte)'F', 0x20, 0x00, 0x00, 0x00, (byte)'W', (byte)'E', (byte)'B', (byte)'P', (byte)'V', (byte)'P', (byte)'8', (byte)' '];

    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        CheckFormatAndExtensions(check);
        CheckId3v2Mp3(check);
        CheckFlac(check);
        CheckMp4M4a(check);
        CheckOggOpus(check);
        await CheckCorruptedAndFileIoAsync(root, check);
    }

    private static void CheckFormatAndExtensions(Action<bool, string> check)
    {
        check(EmbeddedAudioArtwork.IsSupportedExtension("song.mp3")
            && EmbeddedAudioArtwork.IsSupportedExtension("C:\\Music\\track.FLAC")
            && EmbeddedAudioArtwork.IsSupportedExtension(".m4a")
            && EmbeddedAudioArtwork.IsSupportedExtension("mp4")
            && EmbeddedAudioArtwork.IsSupportedExtension("track.ogg")
            && EmbeddedAudioArtwork.IsSupportedExtension("track.opus")
            && EmbeddedAudioArtwork.IsSupportedExtension("track.aac")
            && !EmbeddedAudioArtwork.IsSupportedExtension("video.mkv")
            && !EmbeddedAudioArtwork.IsSupportedExtension("notes.txt")
            && !EmbeddedAudioArtwork.IsSupportedExtension(null),
            "内嵌封面解析器准确识别常见受支持音频容器扩展名并排除无关文件");

        check(EmbeddedAudioArtwork.TryDetectImageFormat(SampleJpeg, out string jm, out string je) && jm == "image/jpeg" && je == ".jpg"
            && EmbeddedAudioArtwork.TryDetectImageFormat(SamplePng, out string pm, out string pe) && pm == "image/png" && pe == ".png"
            && EmbeddedAudioArtwork.TryDetectImageFormat(SampleWebP, out string wm, out string we) && wm == "image/webp" && we == ".webp"
            && !EmbeddedAudioArtwork.TryDetectImageFormat(Encoding.UTF8.GetBytes("<html>not image</html>"), out _, out _)
            && !EmbeddedAudioArtwork.TryDetectImageFormat([0xFF, 0xD8], out _, out _),
            "内嵌封面魔数校验精准识别 JPEG/PNG/WebP 并拒绝伪造或截断载荷");
    }

    private static void CheckId3v2Mp3(Action<bool, string> check)
    {
        // 1. ID3v2.3: back cover (type 4) + front cover (type 3, UTF-16 BOM description) -> prefers front cover
        byte[] backApic = BuildId3v234Frame("APIC", BuildApicPayload(0, "image/jpeg", 4, "Back"u8.ToArray(), SampleJpeg), synchsafe: false);
        byte[] utf16Desc = [0xFF, 0xFE, (byte)'F', 0x00, (byte)'r', 0x00, (byte)'o', 0x00, (byte)'n', 0x00, (byte)'t', 0x00];
        byte[] frontApic = BuildId3v234Frame("APIC", BuildApicPayload(1, "image/png", 3, utf16Desc, SamplePng), synchsafe: false);
        byte[] mp3v23 = BuildId3Tag(3, 0, [.. backApic, .. frontApic]);
        using (var ms = new MemoryStream(mp3v23))
        {
            var art = EmbeddedAudioArtwork.TryRead(ms, ".mp3");
            check(art is { MimeType: "image/png", FileExtension: ".png" } && art.Bytes.SequenceEqual(SamplePng),
                "MP3 ID3v2.3 正确解析 UTF-16 描述并在多图时优先提取 Front Cover");
        }

        // 2. ID3v2.3 with tag-level unsynchronisation (0xFF -> 0xFF 0x00 inside JPEG header) + extended header
        byte[] extHeader = [0x00, 0x00, 0x00, 0x06, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00];
        byte[] rawBody = [.. extHeader, .. BuildId3v234Frame("APIC", BuildApicPayload(3, "image/jpeg", 3, "Cover"u8.ToArray(), SampleJpeg), synchsafe: false)];
        byte[] unsyncedBody = ApplyUnsynchronisation(rawBody);
        byte[] mp3v23Unsync = BuildId3Tag(3, 0x80 | 0x40, unsyncedBody);
        using (var ms = new MemoryStream(mp3v23Unsync))
        {
            var art = EmbeddedAudioArtwork.TryRead(ms, ".mp3");
            check(art is { MimeType: "image/jpeg", FileExtension: ".jpg" } && art.Bytes.SequenceEqual(SampleJpeg),
                "MP3 ID3v2.3 支持标签级去同步化（Unsynchronisation）与扩展头跳过");
        }

        // 3. ID3v2.4 with synchsafe frame size, Data Length Indicator (0x01), frame-level unsync (0x02), and v2.4 extended header
        byte[] v24Ext = [0x00, 0x00, 0x00, 0x06, 0x01, 0x00]; // synchsafe size 6 inclusive
        byte[] plainApic = BuildApicPayload(3, "image/jpeg", 3, "V24"u8.ToArray(), SampleJpeg);
        byte[] unsyncedApic = ApplyUnsynchronisation(plainApic);
        byte[] dli = EncodeSynchsafe32((uint)plainApic.Length);
        byte[] v24Frame = BuildId3v234Frame("APIC", [.. dli, .. unsyncedApic], synchsafe: true, formatFlags: 0x03);
        byte[] mp3v24 = BuildId3Tag(4, 0x40, [.. v24Ext, .. v24Frame]);
        using (var ms = new MemoryStream(mp3v24))
        {
            var art = EmbeddedAudioArtwork.TryRead(ms, ".mp3");
            check(art is { MimeType: "image/jpeg" } && art.Bytes.SequenceEqual(SampleJpeg),
                "MP3 ID3v2.4 支持 synchsafe 帧大小、帧级去同步化与 Data Length Indicator");
        }

        // 4. ID3v2.4 non-compliant plain uint32 frame size > 127 bytes (common legacy encoder bug)
        byte[] bigJpeg = new byte[200];
        SampleJpeg.CopyTo(bigJpeg, 0);
        byte[] nonSynchFrame = BuildId3v234Frame("APIC", BuildApicPayload(0, "image/jpeg", 3, [], bigJpeg), synchsafe: false);
        byte[] mp3v24Legacy = BuildId3Tag(4, 0, nonSynchFrame);
        using (var ms = new MemoryStream(mp3v24Legacy))
        {
            var art = EmbeddedAudioArtwork.TryRead(ms, ".mp3");
            check(art is { MimeType: "image/jpeg" } && art.Bytes.SequenceEqual(bigJpeg),
                "MP3 ID3v2.4 兼容非标准未按 synchsafe 编码的 APIC 帧大小");
        }

        // 5. ID3v2.2 PIC frame (6-byte header, 3-byte image format)
        using var picPayload = new MemoryStream();
        picPayload.WriteByte(0); // ISO-8859-1
        picPayload.Write("PNG"u8);
        picPayload.WriteByte(3); // Front cover
        picPayload.Write("desc\0"u8);
        picPayload.Write(SamplePng);
        byte[] picBytes = picPayload.ToArray();
        byte[] picFrame =
        [
            (byte)'P', (byte)'I', (byte)'C',
            (byte)((picBytes.Length >> 16) & 0xFF), (byte)((picBytes.Length >> 8) & 0xFF), (byte)(picBytes.Length & 0xFF),
            .. picBytes
        ];
        byte[] mp3v22 = BuildId3Tag(2, 0, picFrame);
        using (var ms = new MemoryStream(mp3v22))
        {
            var art = EmbeddedAudioArtwork.TryRead(ms, ".mp3");
            check(art is { MimeType: "image/png", FileExtension: ".png" } && art.Bytes.SequenceEqual(SamplePng),
                "MP3 ID3v2.2 PIC 帧可正确提取内嵌封面与格式");
        }

        // 6. External URL MIME "-->" is ignored rather than treated as image bytes
        byte[] urlFrame = BuildId3v234Frame("APIC", BuildApicPayload(0, "-->", 3, [], Encoding.ASCII.GetBytes("https://example.com/a.jpg")), synchsafe: false);
        using (var ms = new MemoryStream(BuildId3Tag(3, 0, urlFrame)))
        {
            check(EmbeddedAudioArtwork.TryRead(ms, ".mp3") is null,
                "ID3v2 APIC 指向外部 URL（-->）时安全忽略，不误当内嵌图片字节");
        }
    }

    private static void CheckFlac(Action<bool, string> check)
    {
        byte[] streamInfo = new byte[34];
        byte[] backPic = BuildFlacPictureBlock(4, "image/png", "Back", SamplePng);
        byte[] frontPic = BuildFlacPictureBlock(3, "image/webp", "Front", SampleWebP);

        using var flac = new MemoryStream();
        flac.Write("fLaC"u8);
        WriteFlacBlock(flac, blockType: 0, isLast: false, streamInfo);
        WriteFlacBlock(flac, blockType: 6, isLast: false, backPic);
        WriteFlacBlock(flac, blockType: 6, isLast: true, frontPic);
        flac.Write(new byte[64]); // audio frames

        flac.Position = 0;
        var art = EmbeddedAudioArtwork.TryRead(flac, ".flac");
        check(art is { MimeType: "image/webp", FileExtension: ".webp" } && art.Bytes.SequenceEqual(SampleWebP),
            "FLAC 正确跳过非图片元信息块，并在多个 METADATA_BLOCK_PICTURE 中优先提取 Front Cover WebP");

        // ID3v2-prepended FLAC without APIC falls through to fLaC picture block
        byte[] emptyTitle = BuildId3v234Frame("TIT2", [0, (byte)'A'], synchsafe: false);
        byte[] id3Prefix = BuildId3Tag(3, 0, emptyTitle);
        byte[] prefixedFlac = [.. id3Prefix, .. flac.ToArray()];
        using var ms = new MemoryStream(prefixedFlac);
        var artPrefixed = EmbeddedAudioArtwork.TryRead(ms, ".flac");
        check(artPrefixed is { MimeType: "image/webp" } && artPrefixed.Bytes.SequenceEqual(SampleWebP),
            "前置 ID3v2 标签的 FLAC 文件无 APIC 时自动继续解析 fLaC 内嵌图片块");
    }

    private static void CheckMp4M4a(Action<bool, string> check)
    {
        // 1. Standard M4A: ftyp + mdat + moov/udta/meta(FullBox)/ilst/covr/data
        byte[] ftyp = BuildMp4Box("ftyp", "M4A \0\0\0\0M4A isom"u8.ToArray());
        byte[] mdat = BuildMp4Box("mdat", new byte[1024]);
        byte[] dataPayload = [0x00, 0x00, 0x00, 0x0E, 0x00, 0x00, 0x00, 0x00, .. SamplePng];
        byte[] dataBox = BuildMp4Box("data", dataPayload);
        byte[] covrBox = BuildMp4Box("covr", dataBox);
        byte[] ilstBox = BuildMp4Box("ilst", covrBox);
        byte[] hdlrBox = BuildMp4Box("hdlr", new byte[24]);
        byte[] metaBox = BuildMp4Box("meta", [0x00, 0x00, 0x00, 0x00, .. hdlrBox, .. ilstBox]);
        byte[] udtaBox = BuildMp4Box("udta", metaBox);
        byte[] moovBox = BuildMp4Box("moov", udtaBox);

        using (var ms = new MemoryStream([.. ftyp, .. mdat, .. moovBox]))
        {
            var art = EmbeddedAudioArtwork.TryRead(ms, ".m4a");
            check(art is { MimeType: "image/png", FileExtension: ".png" } && art.Bytes.SequenceEqual(SamplePng),
                "M4A/MP4 跳过前置 mdat 并从尾部 moov/udta/meta/ilst/covr 原子正确提取 PNG 封面");
        }

        // 2. Non-FullBox meta + 64-bit extended box size
        byte[] dataJpeg = BuildMp4Box("data", [0x00, 0x00, 0x00, 0x0D, 0x00, 0x00, 0x00, 0x00, .. SampleJpeg]);
        byte[] nonFullMeta = BuildMp4Box("meta", BuildMp4Box("ilst", BuildMp4Box("covr", dataJpeg)));
        byte[] moov64 = BuildMp4Box64("moov", BuildMp4Box("udta", nonFullMeta));
        using (var ms = new MemoryStream([.. ftyp, .. moov64]))
        {
            var art = EmbeddedAudioArtwork.TryRead(ms, ".mp4");
            check(art is { MimeType: "image/jpeg", FileExtension: ".jpg" } && art.Bytes.SequenceEqual(SampleJpeg),
                "MP4 兼容 64 位扩展盒大小与无 FullBox 头的 meta 原子");
        }
    }

    private static void CheckOggOpus(Action<bool, string> check)
    {
        // 1. OGG Vorbis with lowercase metadata_block_picture= comment
        byte[] vorbisId = [0x01, (byte)'v', (byte)'o', (byte)'r', (byte)'b', (byte)'i', (byte)'s', 0, 0, 0, 0, 2, 0x44, 0xAC, 0, 0];
        string b64Png = Convert.ToBase64String(BuildFlacPictureBlock(3, "image/png", "Vorbis", SamplePng));
        byte[] vorbisComment = BuildVorbisCommentPacket([0x03, (byte)'v', (byte)'o', (byte)'r', (byte)'b', (byte)'i', (byte)'s'],
            ["ARTIST=Test", "metadata_block_picture=" + b64Png]);
        byte[] oggVorbis = [.. BuildOggPages(serial: 1001, bos: true, vorbisId), .. BuildOggPages(serial: 1001, bos: false, vorbisComment)];
        using (var ms = new MemoryStream(oggVorbis))
        {
            var art = EmbeddedAudioArtwork.TryRead(ms, ".ogg");
            check(art is { MimeType: "image/png", FileExtension: ".png" } && art.Bytes.SequenceEqual(SamplePng),
                "OGG Vorbis 正确解析大小写不敏感的 METADATA_BLOCK_PICTURE Base64 封面");
        }

        // 2. Multi-page OGG Opus (>10 KB JPEG spanning multiple Ogg pages with 255-byte lacing + continued flag)
        byte[] multiPageJpeg = new byte[12000];
        SampleJpeg.CopyTo(multiPageJpeg, 0);
        for (int i = SampleJpeg.Length; i < multiPageJpeg.Length; i++) multiPageJpeg[i] = (byte)(i & 0x7F);
        string b64BigJpeg = Convert.ToBase64String(BuildFlacPictureBlock(3, "image/jpeg", "OpusMultiPage", multiPageJpeg));
        byte[] opusHead = Encoding.ASCII.GetBytes("OpusHead\x01\x02\x00\x00\x80\xBB\x00\x00\x00\x00\x00");
        byte[] opusTags = BuildVorbisCommentPacket(Encoding.ASCII.GetBytes("OpusTags"), ["METADATA_BLOCK_PICTURE=" + b64BigJpeg]);
        byte[] opusStream = [.. BuildOggPages(serial: 2002, bos: true, opusHead), .. BuildOggPages(serial: 2002, bos: false, opusTags, maxSegmentsPerPage: 16)];
        using (var ms = new MemoryStream(opusStream))
        {
            var art = EmbeddedAudioArtwork.TryRead(ms, ".opus");
            check(art is { MimeType: "image/jpeg", FileExtension: ".jpg" } && art.Bytes.SequenceEqual(multiPageJpeg),
                "Opus 跨多页 OggS 分片重组 OpusTags 评论包并完整提取超过 10 KB 的内嵌 JPEG 封面");
        }
    }

    private static async Task CheckCorruptedAndFileIoAsync(string root, Action<bool, string> check)
    {
        // Truncated / malformed inputs must cleanly return null without throwing
        byte[][] corruptSamples =
        [
            [],
            [0x00, 0x01, 0x02],
            Encoding.ASCII.GetBytes("ID3\x03\x00\x00\x00\x00\x00\x7F" + "APIC\xFF\xFF\xFF\xFF"),
            Encoding.ASCII.GetBytes("fLaC\x86\xFF\xFF\xFF"),
            [0x00, 0x00, 0x00, 0x00, (byte)'m', (byte)'o', (byte)'o', (byte)'v', 0x00, 0x00, 0x00, 0x01],
            Encoding.ASCII.GetBytes("OggS\x00\x02" + new string('\0', 30)),
            BuildId3Tag(3, 0, BuildId3v234Frame("APIC", BuildApicPayload(0, "image/jpeg", 3, [], Encoding.UTF8.GetBytes("<html>bad</html>")), synchsafe: false))
        ];

        bool allSafe = true;
        foreach (byte[] bad in corruptSamples)
        {
            using var ms = new MemoryStream(bad);
            if (EmbeddedAudioArtwork.TryRead(ms) is not null) allSafe = false;
        }
        check(allSafe, "截断、越界、伪造及非图片载荷的损坏音频输入均安全返回 null 且不抛异常");

        // Oversized > 8 MiB payload rejected cleanly through public TryRead (FLAC and MP4)
        byte[] huge = new byte[EmbeddedAudioArtwork.MaximumBytes + 16];
        SampleJpeg.CopyTo(huge, 0);
        byte[] oversizedFlacBlock = BuildFlacPictureBlock(3, "image/jpeg", "Huge", huge);
        using var oversizedFlac = new MemoryStream();
        oversizedFlac.Write("fLaC"u8);
        WriteFlacBlock(oversizedFlac, blockType: 6, isLast: true, oversizedFlacBlock);
        oversizedFlac.Position = 0;

        byte[] oversizedMp4 =
        [
            .. BuildMp4Box("ftyp", "M4A \0\0\0\0M4A isom"u8.ToArray()),
            .. BuildMp4Box("moov", BuildMp4Box("udta", BuildMp4Box("meta",
                [0, 0, 0, 0, .. BuildMp4Box("ilst", BuildMp4Box("covr", BuildMp4Box("data", [0, 0, 0, 0x0D, 0, 0, 0, 0, .. huge])))])))
        ];
        using var oversizedMp4Stream = new MemoryStream(oversizedMp4);
        check(EmbeddedAudioArtwork.TryRead(oversizedFlac, ".flac") is null
            && EmbeddedAudioArtwork.TryRead(oversizedMp4Stream, ".m4a") is null,
            "超过 8 MiB 上限的内嵌图片被安全拒绝，防止内存膨胀");

        // Real file read & async read + missing file + cancellation
        string file = Path.Combine(root, "embedded-check.mp3");
        byte[] validMp3 = BuildId3Tag(3, 0, BuildId3v234Frame("APIC", BuildApicPayload(3, "image/png", 3, [], SamplePng), synchsafe: false));
        await File.WriteAllBytesAsync(file, validMp3);
        var syncArt = EmbeddedAudioArtwork.TryReadFromFile(file);
        var asyncArt = await EmbeddedAudioArtwork.TryReadFromFileAsync(file);
        var missingArt = EmbeddedAudioArtwork.TryReadFromFile(Path.Combine(root, "does-not-exist.mp3"));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        bool cancelled = false;
        try { await EmbeddedAudioArtwork.TryReadFromFileAsync(file, cts.Token); }
        catch (OperationCanceledException) { cancelled = true; }

        check(syncArt is { MimeType: "image/png" } && syncArt.Bytes.SequenceEqual(SamplePng)
            && asyncArt is { MimeType: "image/png" } && asyncArt.Bytes.SequenceEqual(SamplePng)
            && missingArt is null && cancelled,
            "文件同步/异步直读、缺失文件安全返回 null 与取消令牌均符合契约");
    }

    private static byte[] EncodeSynchsafe32(uint value) =>
    [
        (byte)((value >> 21) & 0x7F),
        (byte)((value >> 14) & 0x7F),
        (byte)((value >> 7) & 0x7F),
        (byte)(value & 0x7F)
    ];

    private static byte[] BuildId3Tag(byte major, byte flags, byte[] body)
    {
        byte[] size = EncodeSynchsafe32((uint)body.Length);
        return [(byte)'I', (byte)'D', (byte)'3', major, 0, flags, .. size, .. body];
    }

    private static byte[] BuildId3v234Frame(string id, byte[] payload, bool synchsafe, byte formatFlags = 0)
    {
        byte[] size = new byte[4];
        if (synchsafe) size = EncodeSynchsafe32((uint)payload.Length);
        else BinaryPrimitives.WriteUInt32BigEndian(size, (uint)payload.Length);
        return [.. Encoding.ASCII.GetBytes(id), .. size, 0, formatFlags, .. payload];
    }

    private static byte[] BuildApicPayload(byte encoding, string mime, byte picType, byte[] desc, byte[] image)
    {
        using var ms = new MemoryStream();
        ms.WriteByte(encoding);
        ms.Write(Encoding.ASCII.GetBytes(mime));
        ms.WriteByte(0);
        ms.WriteByte(picType);
        ms.Write(desc);
        ms.WriteByte(0);
        if (encoding is 1 or 2) ms.WriteByte(0);
        ms.Write(image);
        return ms.ToArray();
    }

    private static byte[] ApplyUnsynchronisation(ReadOnlySpan<byte> input)
    {
        using var ms = new MemoryStream(input.Length + 16);
        for (int i = 0; i < input.Length; i++)
        {
            byte b = input[i];
            ms.WriteByte(b);
            if (b == 0xFF && (i + 1 >= input.Length || input[i + 1] == 0x00 || (input[i + 1] & 0xE0) == 0xE0))
                ms.WriteByte(0x00);
        }
        return ms.ToArray();
    }

    private static void WriteFlacBlock(Stream s, int blockType, bool isLast, byte[] data)
    {
        s.WriteByte((byte)((isLast ? 0x80 : 0) | (blockType & 0x7F)));
        s.WriteByte((byte)((data.Length >> 16) & 0xFF));
        s.WriteByte((byte)((data.Length >> 8) & 0xFF));
        s.WriteByte((byte)(data.Length & 0xFF));
        s.Write(data);
    }

    private static byte[] BuildFlacPictureBlock(uint picType, string mime, string desc, byte[] image)
    {
        byte[] mimeBytes = Encoding.ASCII.GetBytes(mime);
        byte[] descBytes = Encoding.UTF8.GetBytes(desc);
        using var ms = new MemoryStream();
        byte[] u32 = new byte[4];
        void WriteU32(uint v) { BinaryPrimitives.WriteUInt32BigEndian(u32, v); ms.Write(u32); }
        WriteU32(picType);
        WriteU32((uint)mimeBytes.Length); ms.Write(mimeBytes);
        WriteU32((uint)descBytes.Length); ms.Write(descBytes);
        WriteU32(500); WriteU32(500); WriteU32(24); WriteU32(0);
        WriteU32((uint)image.Length); ms.Write(image);
        return ms.ToArray();
    }

    private static byte[] BuildMp4Box(string type, byte[] payload)
    {
        byte[] header = new byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(header, (uint)(8 + payload.Length));
        Encoding.ASCII.GetBytes(type).CopyTo(header, 4);
        return [.. header, .. payload];
    }

    private static byte[] BuildMp4Box64(string type, byte[] payload)
    {
        byte[] header = new byte[16];
        BinaryPrimitives.WriteUInt32BigEndian(header, 1);
        Encoding.ASCII.GetBytes(type).CopyTo(header, 4);
        BinaryPrimitives.WriteUInt64BigEndian(header.AsSpan(8, 8), (ulong)(16 + payload.Length));
        return [.. header, .. payload];
    }

    private static byte[] BuildVorbisCommentPacket(byte[] headerMagic, string[] comments)
    {
        using var ms = new MemoryStream();
        ms.Write(headerMagic);
        byte[] u32 = new byte[4];
        void WriteU32Le(uint v) { BinaryPrimitives.WriteUInt32LittleEndian(u32, v); ms.Write(u32); }
        byte[] vendor = "VesperTest"u8.ToArray();
        WriteU32Le((uint)vendor.Length); ms.Write(vendor);
        WriteU32Le((uint)comments.Length);
        foreach (string c in comments)
        {
            byte[] cb = Encoding.UTF8.GetBytes(c);
            WriteU32Le((uint)cb.Length); ms.Write(cb);
        }
        return ms.ToArray();
    }

    private static byte[] BuildOggPages(uint serial, bool bos, byte[] packet, int maxSegmentsPerPage = 255)
    {
        // Split packet into Ogg lacing values (chunks of 255 ending with a < 255 segment)
        var segments = new List<byte>();
        int remaining = packet.Length;
        while (remaining >= 255) { segments.Add(255); remaining -= 255; }
        segments.Add((byte)remaining);

        using var ms = new MemoryStream();
        int segIdx = 0;
        int dataOffset = 0;
        uint pageSeq = bos ? 0u : 1u;
        bool continued = false;

        while (segIdx < segments.Count)
        {
            int count = Math.Min(maxSegmentsPerPage, segments.Count - segIdx);
            int payloadLen = 0;
            for (int i = 0; i < count; i++) payloadLen += segments[segIdx + i];

            byte headerType = (byte)((bos && !continued ? 0x02 : 0) | (continued ? 0x01 : 0));
            byte[] header = new byte[27];
            "OggS"u8.CopyTo(header);
            header[4] = 0;
            header[5] = headerType;
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(14, 4), serial);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(18, 4), pageSeq++);
            header[26] = (byte)count;

            ms.Write(header);
            for (int i = 0; i < count; i++) ms.WriteByte(segments[segIdx + i]);
            ms.Write(packet, dataOffset, payloadLen);

            dataOffset += payloadLen;
            segIdx += count;
            continued = true;
        }
        return ms.ToArray();
    }
}
