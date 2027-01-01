using System.Buffers.Binary;
using iGallery.Core.Services;
using Xunit;

namespace iGallery.Tests;

public sealed class CastV2ProtocolTests
{
    [Fact]
    public void EncodeAndDecodeCastMessage_RoundtripsAllFields()
    {
        var payload = CastV2Protocol.BuildLoadPayload(7, "http://192.168.178.10:12345/media/abc", "video/mp4", "Clip.mp4", isVideo: true);
        var original = new CastMessage("sender-igallery", "transport-99", CastV2Protocol.NsMedia, payload);

        var framed = CastV2Protocol.EncodeMessage(original);
        var declaredLen = BinaryPrimitives.ReadUInt32BigEndian(framed.AsSpan(0, 4));
        Assert.Equal((uint)(framed.Length - 4), declaredLen);

        var decoded = CastV2Protocol.DecodeMessageBody(framed.AsSpan(4));
        Assert.Equal(original.SourceId, decoded.SourceId);
        Assert.Equal(original.DestinationId, decoded.DestinationId);
        Assert.Equal(original.Namespace, decoded.Namespace);
        Assert.Equal(original.PayloadUtf8, decoded.PayloadUtf8);
    }

    [Fact]
    public void BuildPayloads_ContainExpectedTypes()
    {
        Assert.Contains("\"CONNECT\"", CastV2Protocol.BuildConnectPayload());
        Assert.Contains("\"LAUNCH\"", CastV2Protocol.BuildLaunchPayload(1));
        Assert.Contains(CastV2Protocol.DefaultMediaReceiverAppId, CastV2Protocol.BuildLaunchPayload(1));
        Assert.Contains("\"PING\"", CastV2Protocol.BuildPingPayload());
        Assert.Contains("\"PONG\"", CastV2Protocol.BuildPongPayload());
        Assert.Contains("\"PAUSE\"", CastV2Protocol.BuildSimpleMediaPayload("PAUSE", 2, 42));
        Assert.Contains("\"SEEK\"", CastV2Protocol.BuildSeekPayload(3, 42, 12.5));
    }

    [Fact]
    public void DecodeMessageBody_SkipsUnknownFixedWireTypesAndBinaryField()
    {
        // Field 9 (wire type 1, 64-bit fixed) + field 10 (wire type 5, 32-bit fixed) + field 2 ("src")
        byte[] body =
        [
            (9 << 3) | 1, 1, 2, 3, 4, 5, 6, 7, 8,
            (10 << 3) | 5, 9, 10, 11, 12,
            (7 << 3) | 2, 2, 0xFF, 0xFE, // binary payload_binary skipped
            (2 << 3) | 2, 3, (byte)'s', (byte)'r', (byte)'c'
        ];

        var decoded = CastV2Protocol.DecodeMessageBody(body);
        Assert.Equal("src", decoded.SourceId);
    }
}
