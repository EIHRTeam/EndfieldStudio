using System.Reflection;
using System.Runtime.CompilerServices;
using AS = AnimeStudio;

internal static class VfsBlockRegression
{
    public static void Run()
    {
        // One literal followed by a 4095-byte match, encoded in Endfield's LZ4Inv
        // token layout. A legitimate 200x expansion used to fail the 20x guess.
        var encoded = new List<byte> { 0xCD, (byte)'A', 0, 1 };
        int extension = 4095 - 19;
        while (extension >= 255) { encoded.Add(255); extension -= 255; }
        encoded.Add((byte)extension);
        byte[] compressed = Encrypt(encoded.ToArray());
        var file = Fixture((uint)compressed.Length, 4096, 5);
        Layout(file, compressed.Length);
        using (var output = Decode(file, compressed))
            Check(output.Length == 4096 && output.ToArray().All(value => value == (byte)'A'),
                "Highly compressed valid VFS blocks must decode exactly");

        Reject(() => Layout(file, compressed.Length - 1), "Compressed range must remain inside source data");
        var huge = Fixture(20, 1_000_000_000, 5);
        Reject(() => Layout(huge, 20), "Allocation budget must reject huge headers before MemoryStream or pool allocation");
        var invalidNode = Fixture(20, 4096, 5, nodeOffset: 4095, nodeSize: 2);
        Reject(() => Layout(invalidNode, 20), "Node ranges cannot extend beyond decoded bytes");
        var negativeNode = Fixture(20, 4096, 5, nodeOffset: -1);
        Reject(() => Layout(negativeNode, 20), "Negative node offsets cannot be accepted");

        byte[] shortLz4 = Encrypt(new byte[] { 1, (byte)'A' });
        var shortFile = Fixture((uint)shortLz4.Length, 4096, 5);
        using var noOutput = new MemoryStream();
        Reject(() => DecodeTo(shortFile, shortLz4, noOutput), "Short decoder output must be an error");
        Check(noOutput.Length == 0, "Failed decompression must never publish uninitialized ArrayPool bytes");
        var raw = Fixture(8, 8, 0);
        using var rawOutput = new MemoryStream();
        Reject(() => DecodeTo(raw, new byte[4], rawOutput), "Short uncompressed blocks must not be silently accepted");
        Check(rawOutput.Length == 0, "Truncated raw blocks must not publish partial bytes");

        // PreProcessing can leave a correctly identified VFS file unchanged.
        // The dispatcher must reach the VFS parser, including its strict errors,
        // rather than silently returning an empty manager for that file type.
        var manager = new AS.AssetsManager {
            Game = AS.GameManager.GetGame(AS.GameType.ArknightsEndfield), ThrowOnLoadError = true };
        using var badVfs = new AS.FileReader("dispatcher-fixture.ab", new MemoryStream(new byte[512]));
        badVfs.FileType = AS.FileType.VFSFile;
        bool dispatched = false;
        try
        {
            typeof(AS.AssetsManager).GetMethod("LoadFile", BindingFlags.Instance | BindingFlags.NonPublic,
                binder: null, types: new[] { typeof(AS.FileReader) }, modifiers: null)!.Invoke(manager, new object[] { badVfs });
        }
        catch (TargetInvocationException exception) when (exception.InnerException?.Message == "Not a VFS file / VFS version mismatch")
        { dispatched = true; }
        Check(dispatched, "Identified VFS input must be dispatched to its parser, never silently ignored");
        ProtectedBlocks();
        Vfs0x80Decryption();

        Console.WriteLine("PASS: high-ratio VFS LZ4, source/node bounds, preallocation budget, truncated input, strict decoding, and explicit VFS dispatch");
    }


    // 1.7.2 起，块索引里 flags 带 0x80 的块会多一个 uint32；数据区是受保护的密文。
    // 解析时少读这 4 字节会让后续块整体错位（曾表现为 nodesCount too large）。
    private static void ProtectedBlocks()
    {
        uint Cat(ushort hi, ushort lo) => ((uint)hi << 16) | lo;
        uint RotR32(uint v, int c) => (v >> c) | (v << (32 - c));

        var payload = new List<byte>();
        // 块记录按大端读（ReadBlocksInfos 只对计数部分临时切到小端），额外字段同样按原端序读。
        void U16(ushort value) => payload.AddRange(BitConverter.GetBytes(System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(value)));

        const uint blocksCount = 2;
        // blocksCount = RotR(Cat(lo^hi, lo), 18) ^ 0x91CE0A4F  →  Cat = RotL(count ^ key, 18)
        uint mixed = blocksCount ^ 0x91CE0A4F;
        uint catValue = (mixed << 18) | (mixed >> 14);
        ushort lo = (ushort)catValue;
        ushort hi = (ushort)((catValue >> 16) ^ lo);
        uint encCount = ((uint)hi << 16) | lo;
        uint rawCount = System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(encCount) ^ 0x8A7BF723;
        payload.AddRange(BitConverter.GetBytes(rawCount));

        // flags = C ^ RotL(flags0, 14) ^ 0x523F，取 a0 = a1 = 0 → flags0 = 0
        ushort C0 = (ushort)(0x0000 ^ 0x523F);
        ushort C1 = (ushort)(0x0080 ^ 0x523F);
        U16(0x1111); U16(0x2222); U16(C0); U16(0x9CD6); U16(0x3333);
        uint expectedUs0 = RotR32(Cat((ushort)(0x1111 ^ C0 ^ 0xA121), C0), 18) ^ 0xF74324EE;
        uint expectedCs0 = RotR32(Cat((ushort)(0x2222 ^ 0x3333 ^ 0xA121), 0x3333), 18) ^ 0xF74324EE;

        U16(0x4444); U16(0x5555); U16(C1); U16(0x9CD6); U16(0x6666);
        uint expectedUs1 = RotR32(Cat((ushort)(0x4444 ^ C1 ^ 0xA121), C1), 18) ^ 0xF74324EE;
        uint expectedCs1 = RotR32(Cat((ushort)(0x5555 ^ 0x6666 ^ 0xA121), 0x6666), 18) ^ 0xF74324EE;
        // 种子是块记录里唯一的小端字段。
        payload.AddRange(BitConverter.GetBytes(0x0BDDC1B0u));

        using var infoReader = new AS.FileReader("blocks-info", new MemoryStream(payload.ToArray()));
        infoReader.Endian = AS.EndianType.BigEndian;
        var blocks = AS.VFSUtils.ReadBlocksInfos(infoReader, AS.GameType.ArknightsEndfield);
        Check(blocks.Count == 2, "Two blocks must be decoded from the index");
        Check((int)blocks[0].flags == 0 && blocks[0].uncompressedSize == expectedUs0
              && blocks[0].compressedSize == expectedCs0, "Plain block fields must stay byte-exact");
        Check(((int)blocks[1].flags & 0x80) != 0 && blocks[1].extra == 0x0BDDC1B0,
            "Protected block must consume its trailing little-endian seed instead of shifting the stream");
        Check(blocks[1].uncompressedSize == expectedUs1 && blocks[1].compressedSize == expectedCs1,
            "Protected block sizes must decode exactly like plain blocks");

        var file = (AS.VFSFile)RuntimeHelpers.GetUninitializedObject(typeof(AS.VFSFile));
        void Field(string name, object value) => typeof(AS.VFSFile).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(file, value);
        Field("allocationBudget", 1024L * 1024);
        Field("m_BlocksInfo", new List<AS.BundleFile.StorageBlock> {
            new() { compressedSize = 8, uncompressedSize = 8, flags = (AS.StorageBlockFlags)0 },
            new() { compressedSize = 32, uncompressedSize = 4096, flags = (AS.StorageBlockFlags)0x80, extra = 1 },
        });
        Field("m_DirectoryInfo", new List<AS.BundleFile.Node> { new() { offset = 0, size = 4104, path = "CAB-fixture" } });
        Layout(file, 40);
        var source = new byte[40];
        Array.Fill(source, (byte)'A', 0, 8);
        using var output = Decode(file, source);
        Check(output.Length == 8 + 4096, "Protected blocks must still occupy their declared size");
        Check(output.ToArray().Take(8).All(b => b == (byte)'A'), "Plain block bytes must be preserved");
        Check(output.ToArray().Skip(8).All(b => b == 0), "Protected block bytes must be zero-filled");
        Console.WriteLine("PASS: 0x80 block index (little-endian seed), unknown seeds zero-filled with correct layout");
    }

    // 真实 1.7.2 密文块（8b817feb…ab 中的 Texture2D 头块），每个种子一个：
    // 0x80 XOR 层之后是 LZ4Inv 流，明文末尾固定含 "archive:/CAB-<cab>" 与 ".resS"。
    private static void Vfs0x80Decryption()
    {
        var vectors = new[]
        {
            (Seed: 0x0BDDC1B0u, Size: 220,
             Hex: "EA916FB983A091E0DAB1341F4B3BB196E1A9428DEEC910FDD1EA6F7C8948E326D19E710BC3A034CEA6C86B7C3749EEA7D19A77C781A079D9BE6A7FFCD15964A0D19A7A6FB32C3C94BFCD3F83FB1EEEA6D1FB09BDEBC98BF185EB283D38648892B2A84260B494D3A089680944697FDA94E4A34B69BA9760A18B3F5819BD2DEE83C38855E2E6D3D594",
             Sha: "FC4B1F9C18EF06821F4029BFAEBE0A2B8FE21FA228ED22ADD0C955EE8CFE55FA"),
            (Seed: 0x0BDDC9B0u, Size: 216,
             Hex: "D348C63E04FBF9AE3DDF70D8973281D9D87FFA2D04FBC2DE530F0E2F9744EF86A84FD8491DFBFADE525103AE6540E98BEA4FC05B05FBB15E539589A91B40E49BD8C3983904FB6A2171C403AF012197E58026BEF33ED4679F1164659BF372DCB1DF7BF1DF32CD2DE66BAA379DF179D5B5D178FE6A30C30FBB3562038A3152CBF48D3C9B6F",
             Sha: "17A0FF56F62F77E39794DEECC48B522757E6E0EE98ADBDE6C1E15EA8C857A406"),
        };
        foreach (var (seed, size, hex, sha) in vectors)
        {
            var cipher = Convert.FromHexString(hex);
            var file = (AS.VFSFile)RuntimeHelpers.GetUninitializedObject(typeof(AS.VFSFile));
            void Field(string name, object value) => typeof(AS.VFSFile).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(file, value);
            Field("allocationBudget", 1024L * 1024);
            Field("m_BlocksInfo", new List<AS.BundleFile.StorageBlock> {
                new() { compressedSize = (uint)cipher.Length, uncompressedSize = (uint)size, flags = (AS.StorageBlockFlags)0x85, extra = seed } });
            Field("m_DirectoryInfo", new List<AS.BundleFile.Node> { new() { offset = 0, size = size, path = "CAB-fixture" } });
            Layout(file, cipher.Length);
            using var output = Decode(file, cipher);
            var plain = output.ToArray();
            Check(plain.Length == size, $"Seed 0x{seed:X8} must decode to exactly {size} bytes");
            var text = System.Text.Encoding.ASCII.GetString(plain);
            Check(text.Contains("archive:/CAB-") && text.Contains(".resS"), $"Seed 0x{seed:X8} plaintext must carry the Texture2D resS path");
            Check(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(plain)) == sha, $"Seed 0x{seed:X8} plaintext must be byte-exact");

            // 密文被改动必须报错，不能静默产出错误字节。
            var corrupt = (byte[])cipher.Clone();
            corrupt[0] ^= 0x5A;
            using var sink = new MemoryStream();
            Reject(() => DecodeTo(file, corrupt, sink), $"Corrupted seed 0x{seed:X8} block must fail the exact-length check");
        }

        // XOR 层对称：同一调用加密再解密应还原；未知种子或超过 1 MiB 不动数据。
        var sample = Enumerable.Range(0, 4099).Select(i => (byte)(i * 31)).ToArray();
        var roundTrip = (byte[])sample.Clone();
        Check(AS.VFSUtils.Decrypt0x80Block(roundTrip, 0x0BDDC9B0) && AS.VFSUtils.Decrypt0x80Block(roundTrip, 0x0BDDC9B0)
              && roundTrip.SequenceEqual(sample), "0x80 keystream must be symmetric across row boundaries");
        var untouched = (byte[])sample.Clone();
        Check(!AS.VFSUtils.Decrypt0x80Block(untouched, 0x12345678) && untouched.SequenceEqual(sample), "Unknown seeds must leave data untouched");
        Check(!AS.VFSUtils.Decrypt0x80Block(new byte[AS.VFSUtils.Vfs0x80MaxCompressedSize + 1], 0x0BDDC1B0), "Blocks beyond the u16 row counter must be rejected");
        Console.WriteLine("PASS: 0x80 XOR keystream (both known seeds, real ciphertext, exact LZ4Inv output, corruption rejected)");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Reject(Action action, string message)
    {
        try { action(); }
        catch (TargetInvocationException e) when (e.InnerException is IOException or AS.AllocBudgetExceededException) { return; }
        throw new InvalidOperationException(message);
    }

    private static AS.VFSFile Fixture(uint compressed, uint uncompressed, int flags, long nodeOffset = 0, long? nodeSize = null)
    {
        var file = (AS.VFSFile)RuntimeHelpers.GetUninitializedObject(typeof(AS.VFSFile));
        void Field(string name, object value) => typeof(AS.VFSFile).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(file, value);
        Field("allocationBudget", 1024L * 1024);
        Field("m_BlocksInfo", new List<AS.BundleFile.StorageBlock> { new() {
            compressedSize = compressed, uncompressedSize = uncompressed, flags = (AS.StorageBlockFlags)flags } });
        Field("m_DirectoryInfo", new List<AS.BundleFile.Node> { new() { offset = nodeOffset, size = nodeSize ?? uncompressed, path = "CAB-fixture" } });
        return file;
    }

    private static void Layout(AS.VFSFile file, long bytes) => typeof(AS.VFSFile)
        .GetMethod("ValidateLayout", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(file, new object[] { 0L, bytes, "fixture.ab" });

    private static byte[] Encrypt(byte[] bytes)
    {
        // VFS uses a ciphertext-independent XOR keystream, so the same operation
        // encodes a controlled test payload and decrypts it during ReadBlocks.
        AS.VFSUtils.DecryptBlock(bytes, AS.GameType.ArknightsEndfield);
        return bytes;
    }

    private static MemoryStream Decode(AS.VFSFile file, byte[] compressed)
    {
        var output = new MemoryStream();
        DecodeTo(file, compressed, output);
        return output;
    }

    private static void DecodeTo(AS.VFSFile file, byte[] bytes, Stream output)
    {
        using var source = new MemoryStream(new byte[Math.Max(512, bytes.Length)], writable: true);
        using var reader = new AS.FileReader("fixture.ab", source);
        source.Position = 0;
        source.Write(bytes);
        source.SetLength(bytes.Length);
        source.Position = 0;
        typeof(AS.VFSFile).GetMethod("ReadBlocks", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(file, new object[] { reader, output, AS.GameType.ArknightsEndfield });
    }
}
