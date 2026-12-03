using TypeWhisper.Plugin.FishAudio;

public sealed class MessagePackTests
{
    [Theory]
    [InlineData(0L, "00")]
    [InlineData(127L, "7F")]
    [InlineData(128L, "CC80")]
    [InlineData(255L, "CCFF")]
    [InlineData(256L, "CD0100")]
    [InlineData(65535L, "CDFFFF")]
    [InlineData(65536L, "CE00010000")]
    [InlineData(4294967295L, "CEFFFFFFFF")]
    [InlineData(4294967296L, "CF0000000100000000")]
    [InlineData(long.MaxValue, "CF7FFFFFFFFFFFFFFF")]
    [InlineData(-1L, "FF")]
    [InlineData(-32L, "E0")]
    [InlineData(-33L, "D0DF")]
    [InlineData(-128L, "D080")]
    [InlineData(-129L, "D1FF7F")]
    [InlineData(-32768L, "D18000")]
    [InlineData(-32769L, "D2FFFF7FFF")]
    [InlineData(-2147483648L, "D280000000")]
    [InlineData(-2147483649L, "D3FFFFFFFF7FFFFFFF")]
    [InlineData(long.MinValue, "D38000000000000000")]
    public void IntegersUseTheSmallestEncodingAndRoundTrip(long value, string hex)
    {
        Assert.Equal(hex, Convert.ToHexString(MessagePack.Encode(value)));
        Assert.Equal(value, MessagePack.Decode(Convert.FromHexString(hex)));
    }

    [Fact]
    public void OtherIntegerTypesAndLargeUnsignedValuesEncode()
    {
        Assert.Equal("10", Convert.ToHexString(MessagePack.Encode(16)));
        Assert.Equal("CD3E80", Convert.ToHexString(MessagePack.Encode((ushort)16000)));
        Assert.Equal("CFFFFFFFFFFFFFFFFF", Convert.ToHexString(MessagePack.Encode(ulong.MaxValue)));
        Assert.Equal(ulong.MaxValue, MessagePack.Decode(Convert.FromHexString("CFFFFFFFFFFFFFFFFF")));
        // Unsigned and signed encodings of small values decode the same.
        Assert.Equal(5L, MessagePack.Decode(Convert.FromHexString("CC05")));
        Assert.Equal(5L, MessagePack.Decode(Convert.FromHexString("D30000000000000005")));
    }

    [Fact]
    public void ScalarsRoundTrip()
    {
        Assert.Equal("C0", Convert.ToHexString(MessagePack.Encode(null)));
        Assert.Equal("C3", Convert.ToHexString(MessagePack.Encode(true)));
        Assert.Equal("C2", Convert.ToHexString(MessagePack.Encode(false)));
        Assert.Equal("CB3FF8000000000000", Convert.ToHexString(MessagePack.Encode(1.5)));
        Assert.Equal("CB3FF8000000000000", Convert.ToHexString(MessagePack.Encode(1.5f)));
        Assert.Null(MessagePack.Decode([0xC0]));
        Assert.Equal(true, MessagePack.Decode([0xC3]));
        Assert.Equal(false, MessagePack.Decode([0xC2]));
        Assert.Equal(1.5, MessagePack.Decode(Convert.FromHexString("CB3FF8000000000000")));
        Assert.Equal(1.5, MessagePack.Decode(Convert.FromHexString("CA3FC00000")));
    }

    [Theory]
    [InlineData(0, "A0")]
    [InlineData(31, "BF")]
    [InlineData(32, "D920")]
    [InlineData(255, "D9FF")]
    [InlineData(256, "DA0100")]
    [InlineData(65536, "DB00010000")]
    public void StringsCarryTheirByteLength(int length, string header)
    {
        var text = new string('a', length);
        var encoded = MessagePack.Encode(text);
        Assert.Equal(header, Convert.ToHexString(encoded[..(header.Length / 2)]));
        Assert.Equal(text, MessagePack.Decode(encoded));
        // UTF-8 lengths count bytes, not characters.
        Assert.Equal("A6C3A47069C3B6", Convert.ToHexString(MessagePack.Encode("äpiö"))[..14]);
        Assert.Equal("äpiö", MessagePack.Decode(MessagePack.Encode("äpiö")));
    }

    [Theory]
    [InlineData(0, "C400")]
    [InlineData(255, "C4FF")]
    [InlineData(256, "C50100")]
    [InlineData(3200, "C50C80")]
    [InlineData(65536, "C600010000")]
    public void BinaryKeepsItsBytes(int length, string header)
    {
        var bytes = Enumerable.Range(0, length).Select(i => (byte)i).ToArray();
        var encoded = MessagePack.Encode(bytes);
        Assert.Equal(header, Convert.ToHexString(encoded[..(header.Length / 2)]));
        Assert.Equal(bytes, MessagePack.Decode(encoded));
        Assert.Equal(encoded, MessagePack.Encode(new ReadOnlyMemory<byte>(bytes)));
    }

    [Fact]
    public void ArraysAndMapsNest()
    {
        // The audio_done message, byte for byte.
        var done = MessagePack.Encode(new Dictionary<string, object?> { ["type"] = "audio_done" });
        Assert.Equal("81A474797065AA617564696F5F646F6E65", Convert.ToHexString(done));

        var value = new Dictionary<string, object?>
        {
            ["type"] = "config",
            ["audio"] = new Dictionary<string, object?> { ["format"] = "pcm_s16le", ["sample_rate"] = 16000, ["channels"] = 1 },
            ["language_hints"] = new[] { "de", "en" },
            ["empty"] = new List<object?>(),
            ["nil"] = null
        };
        var decoded = Assert.IsType<Dictionary<string, object?>>(MessagePack.Decode(MessagePack.Encode(value)));
        Assert.Equal("config", decoded["type"]);
        Assert.Equal(16000L, Assert.IsType<Dictionary<string, object?>>(decoded["audio"])["sample_rate"]);
        Assert.Equal(["de", "en"], Assert.IsType<List<object?>>(decoded["language_hints"]).Cast<string>());
        Assert.Empty(Assert.IsType<List<object?>>(decoded["empty"]));
        Assert.True(decoded.ContainsKey("nil")); Assert.Null(decoded["nil"]);

        var sixteen = Enumerable.Range(0, 16).Select(i => (object?)i).ToList();
        Assert.Equal("DC0010", Convert.ToHexString(MessagePack.Encode(sixteen))[..6]);
        Assert.Equal("9F", Convert.ToHexString(MessagePack.Encode(sixteen.Take(15).ToList()))[..2]);
        var bigMap = Enumerable.Range(0, 16).ToDictionary(i => "k" + i, i => (object?)i);
        Assert.Equal("DE0010", Convert.ToHexString(MessagePack.Encode(bigMap))[..6]);
        Assert.Equal(16, Assert.IsType<Dictionary<string, object?>>(MessagePack.Decode(MessagePack.Encode(bigMap))).Count);
    }

    [Fact]
    public void IntegerMapKeysBecomeStrings()
    {
        var map = Assert.IsType<Dictionary<string, object?>>(MessagePack.Decode(Convert.FromHexString("82" + "01" + "A161" + "FF" + "A162")));
        Assert.Equal("a", map["1"]); Assert.Equal("b", map["-1"]);
    }

    [Theory]
    [InlineData("")] // nothing
    [InlineData("C1")] // never used
    [InlineData("D401FF")] // fixext 1
    [InlineData("C7010100")] // ext 8
    [InlineData("A3616263FF")] // trailing byte
    [InlineData("A361")] // string ends early
    [InlineData("C5FFFF00")] // binary longer than the data
    [InlineData("DDFFFFFFFF")] // array header far beyond the data
    [InlineData("DF7FFFFFFF")] // map header far beyond the data
    [InlineData("CD01")] // integer ends early
    [InlineData("A2C328")] // invalid UTF-8
    [InlineData("81C3A161")] // boolean map key
    public void MalformedDataIsRefused(string hex) =>
        Assert.Throws<InvalidDataException>(() => MessagePack.Decode(Convert.FromHexString(hex)));

    [Fact]
    public void DeepNestingIsRefused()
    {
        var nested = Enumerable.Repeat((byte)0x91, MessagePack.MaximumDepth + 2).Append((byte)0xC0).ToArray();
        Assert.Throws<InvalidDataException>(() => MessagePack.Decode(nested));
        var allowed = Enumerable.Repeat((byte)0x91, MessagePack.MaximumDepth).Append((byte)0xC0).ToArray();
        Assert.IsType<List<object?>>(MessagePack.Decode(allowed));
    }

    [Fact]
    public void UnsupportedValuesAreNotEncoded() =>
        Assert.Throws<ArgumentException>(() => MessagePack.Encode(new DateTime(2026, 12, 3)));
}
