using System;
using System.Collections.Generic;
using JulMar.Smpp;
using JulMar.Smpp.Pdu;
using JulMar.Smpp.Utility;
using Xunit;

namespace Smpp.NET.Tests
{
    /// <summary>
    /// Testy kadrowania PDU w buforze odbiorczym.
    /// Regresja na buga: PDU sklejone w jednym segmencie TCP były gubione po cichu.
    /// </summary>
    public class FramingTests
    {
        private static byte[] Serialize(SmppPdu pdu)
        {
            SmppByteStream bs = new SmppByteStream();
            pdu.Serialize(new SmppWriter(bs, SmppVersion.SMPP_V34));
            return bs.GetBuffer();
        }

        private static byte[] EnquireLinkPdu()
        {
            return Serialize(new enquire_link());
        }

        private static byte[] Concat(params byte[][] buffers)
        {
            int total = 0;
            foreach (var b in buffers) total += b.Length;

            byte[] result = new byte[total];
            int offset = 0;
            foreach (var b in buffers)
            {
                Array.Copy(b, 0, result, offset, b.Length);
                offset += b.Length;
            }
            return result;
        }

        private static int PacketLength(byte[] buffer, int offset = 0)
        {
            return BitConverter.ToInt32(new byte[] { buffer[offset + 3], buffer[offset + 2], buffer[offset + 1], buffer[offset] }, 0);
        }

        [Fact]
        public void TwoCompletePdusInOneBuffer_BothAreProcessed()
        {
            byte[] pdu1 = EnquireLinkPdu();
            byte[] pdu2 = EnquireLinkPdu();
            byte[] buffer = Concat(pdu1, pdu2);

            var session = new SmppSession("tests");
            var processed = new List<byte[]>();
            int consumed = session.FrameIncomingBuffer(buffer, buffer.Length, b => processed.Add(b), out int nextReadSize);

            Assert.Equal(2, processed.Count);
            Assert.Equal(pdu1.Length + pdu2.Length, consumed);
            Assert.Equal(SmppPdu.REQUIRED_SIZE, nextReadSize);
        }

        [Fact]
        public void CoalescedDeliverSm_SubmitSm_BothSlicesParseToCorrectTypes()
        {
            byte[] submit = Serialize(new submit_sm());
            byte[] deliver = Serialize(new deliver_sm());
            byte[] buffer = Concat(submit, deliver);

            var session = new SmppSession("tests");
            var processed = new List<byte[]>();
            int consumed = session.FrameIncomingBuffer(buffer, buffer.Length, b => processed.Add(b), out int _);

            Assert.Equal(2, processed.Count);
            Assert.Equal(buffer.Length, consumed);
            Assert.IsType<submit_sm>(SmppPdu.Create(new SmppByteStream(processed[0])));
            Assert.IsType<deliver_sm>(SmppPdu.Create(new SmppByteStream(processed[1])));
        }

        [Fact]
        public void CompletePduFollowedByPartialHeader_PduProcessedAndLeftoverKept()
        {
            byte[] pdu1 = EnquireLinkPdu();
            byte[] partialHeader = new byte[] { 0x00, 0x00, 0x00 }; // 3 of 16 header bytes
            byte[] buffer = Concat(pdu1, partialHeader);

            var session = new SmppSession("tests");
            var processed = new List<byte[]>();
            int consumed = session.FrameIncomingBuffer(buffer, buffer.Length, b => processed.Add(b), out int nextReadSize);

            Assert.Single(processed);
            Assert.Equal(pdu1.Length, consumed);
            Assert.Equal(SmppPdu.REQUIRED_SIZE - partialHeader.Length, nextReadSize);
        }

        [Fact]
        public void CompletePduFollowedByPartialBody_WaitsForMissingBodyBytes()
        {
            byte[] pdu1 = EnquireLinkPdu();

            // Header declaring a 40-byte PDU, but only the header (16 bytes) is present.
            byte[] incomplete = new byte[SmppPdu.REQUIRED_SIZE];
            byte[] lengthBytes = BitConverter.GetBytes(40);
            incomplete[0] = lengthBytes[3];
            incomplete[1] = lengthBytes[2];
            incomplete[2] = lengthBytes[1];
            incomplete[3] = lengthBytes[0];

            byte[] buffer = Concat(pdu1, incomplete);

            var session = new SmppSession("tests");
            var processed = new List<byte[]>();
            int consumed = session.FrameIncomingBuffer(buffer, buffer.Length, b => processed.Add(b), out int nextReadSize);

            Assert.Single(processed);
            Assert.Equal(pdu1.Length, consumed);
            Assert.Equal(40 - SmppPdu.REQUIRED_SIZE, nextReadSize);
        }

        [Fact]
        public void FragmentedHeaderOnly_NothingProcessed_WaitsForRest()
        {
            byte[] buffer = new byte[] { 0x00, 0x00, 0x00, 0x10, 0x00, 0x00, 0x00, 0x15 }; // 8 of 16 bytes

            var session = new SmppSession("tests");
            var processed = new List<byte[]>();
            int consumed = session.FrameIncomingBuffer(buffer, buffer.Length, b => processed.Add(b), out int nextReadSize);

            Assert.Empty(processed);
            Assert.Equal(0, consumed);
            Assert.Equal(SmppPdu.REQUIRED_SIZE - buffer.Length, nextReadSize);
        }

        [Fact]
        public void GarbageHeaderSkipped_ProcessingContinuesOnNextPdu()
        {
            // First 16 bytes declare an invalid length (5 < 16) - must be skipped.
            byte[] garbage = new byte[SmppPdu.REQUIRED_SIZE];
            byte[] lengthBytes = BitConverter.GetBytes(5);
            garbage[0] = lengthBytes[3];
            garbage[1] = lengthBytes[2];
            garbage[2] = lengthBytes[1];
            garbage[3] = lengthBytes[0];

            byte[] good = EnquireLinkPdu();
            byte[] buffer = Concat(garbage, good);

            var session = new SmppSession("tests");
            var processed = new List<byte[]>();
            int consumed = session.FrameIncomingBuffer(buffer, buffer.Length, b => processed.Add(b), out int _);

            Assert.Single(processed);
            Assert.Equal(garbage.Length + good.Length, consumed);
            Assert.Equal(PacketLength(good), PacketLength(processed[0]));
        }

        [Fact]
        public void EmptyBuffer_WaitsForFullHeader()
        {
            var session = new SmppSession("tests");
            int consumed = session.FrameIncomingBuffer(new byte[0], 0, _ => Assert.Fail("Should not be called"), out int nextReadSize);

            Assert.Equal(0, consumed);
            Assert.Equal(SmppPdu.REQUIRED_SIZE, nextReadSize);
        }
    }
}
