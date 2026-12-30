using HantekDso.Core.Protocol;

namespace HantekDso.Core.Tests;

public class ProtocolTests
{
    [Fact]
    public void Build_EchoFrame_HasExpectedLayoutAndChecksum()
    {
        byte[] frame = DsoFrame.Build(DsoCommands.Echo, [0x55, 0xAA]);

        Assert.Equal(DsoFrame.MarkNormal, frame[0]);
        Assert.Equal(0x04, frame[1]); // cmd + 2 payload + checksum
        Assert.Equal(0x00, frame[2]);
        Assert.Equal(DsoCommands.Echo, frame[3]);
        Assert.Equal(0x55, frame[4]);
        Assert.Equal(0xAA, frame[5]);
        Assert.Equal(DsoFrame.Checksum(frame.AsSpan(0, frame.Length - 1)), frame[^1]);
        Assert.Equal(7, frame.Length);
    }

    [Fact]
    public void Build_DebugMarker_IsPreserved()
    {
        byte[] frame = DsoFrame.Build(0x11, "ls"u8, DsoFrame.MarkDebug);
        Assert.Equal(DsoFrame.MarkDebug, frame[0]);
        DsoDeframer deframer = new();
        DsoPacket packet = Assert.Single(deframer.Feed(frame));
        Assert.Equal(DsoFrame.MarkDebug, packet.Marker);
        Assert.Equal(0x11, packet.Command);
        Assert.Equal("ls"u8.ToArray(), packet.Payload);
    }

    [Fact]
    public void Deframer_ReassemblesByteByByte()
    {
        DsoDeframer deframer = new();
        byte[] frame = DsoFrame.Build(0x82, Enumerable.Range(0, 200).Select(i => (byte)i).ToArray());
        List<DsoPacket> packets = [];
        foreach (byte b in frame)
        {
            packets.AddRange(deframer.Feed([b]));
        }

        DsoPacket packet = Assert.Single(packets);
        Assert.Equal(0x82, packet.Command);
        Assert.True(packet.IsReply);
        Assert.Equal(0x02, packet.RequestCommand);
        Assert.Equal(200, packet.Payload.Length);
        Assert.Equal(0, deframer.BufferedBytes);
    }

    [Fact]
    public void Deframer_SkipsGarbageAndResynchronisesAfterBadChecksum()
    {
        DsoDeframer deframer = new();
        byte[] bad = DsoFrame.Build(0x01, [1, 2, 3]);
        bad[^1] ^= 0xFF;
        byte[] good = DsoFrame.Build(0x01, [4, 5, 6]);
        byte[] input = [0x00, 0xFF, 0x53, 0x00, .. bad, 0x99, .. good];

        IReadOnlyList<DsoPacket> packets = deframer.Feed(input);

        DsoPacket packet = Assert.Single(packets);
        Assert.Equal(new byte[] { 4, 5, 6 }, packet.Payload);
        Assert.True(deframer.DroppedBytes > 0);
    }

    [Fact]
    public void Deframer_AcceptsWildcardChecksumOnReplies()
    {
        DsoDeframer deframer = new();
        byte[] frame = DsoFrame.Build(0x82, [0x02, 0x04]);
        frame[^1] = DsoFrame.WildcardChecksum;
        DsoPacket packet = Assert.Single(deframer.Feed(frame));
        Assert.Equal(new byte[] { 0x02, 0x04 }, packet.Payload);
    }

    [Fact]
    public void Deframer_ParsesMultipleFramesInOneChunk()
    {
        DsoDeframer deframer = new();
        byte[] first = DsoFrame.Build(0x82, [0x00, 0x10, 0x00, 0x00]);
        byte[] second = DsoFrame.Build(0x82, [0x02, 0x04]);
        IReadOnlyList<DsoPacket> packets = deframer.Feed([.. first, .. second]);
        Assert.Equal(2, packets.Count);
        Assert.Equal(0x00, packets[0].Payload[0]);
        Assert.Equal(0x02, packets[1].Payload[0]);
    }

    [Fact]
    public void Build_RejectsOversizedPayload()
    {
        Assert.Throws<ArgumentException>(() => DsoFrame.Build(0x00, new byte[0x10000]));
    }
}
