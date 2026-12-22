using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using JulMar.Smpp;
using JulMar.Smpp.Elements;
using JulMar.Smpp.Pdu;
using JulMar.Smpp.Utility;
using Xunit;

namespace Smpp.NET.Tests
{
    public class PduParsingTests
    {
        private static byte[] Serialize(SmppPdu pdu)
        {
            SmppByteStream bs = new SmppByteStream();
            pdu.Serialize(new SmppWriter(bs, SmppVersion.SMPP_V34));
            return bs.GetBuffer();
        }

        [Fact]
        public void Create_BufferLongerThanPdu_ParsesOnlyTheDeclaredPdu()
        {
            // deliver_sm with a body (length_ > 16) followed by 16 bytes of garbage.
            byte[] pdu = Serialize(new deliver_sm { Message = "test" });
            Assert.True(pdu.Length > SmppPdu.REQUIRED_SIZE);

            byte[] garbage = new byte[SmppPdu.REQUIRED_SIZE];
            for (int i = 0; i < garbage.Length; i++) garbage[i] = 0xFF;

            byte[] combined = new byte[pdu.Length + garbage.Length];
            Array.Copy(pdu, combined, pdu.Length);
            Array.Copy(garbage, 0, combined, pdu.Length, garbage.Length);

            SmppPdu parsed = SmppPdu.Create(new SmppByteStream(combined));

            var deliver = Assert.IsType<deliver_sm>(parsed);
            Assert.Equal("test", deliver.Message);
            // The garbage must not be interpreted as optional parameters of the PDU.
            Assert.Equal(0, deliver.GetOptionalElementCount(unchecked((short)0xFFFF)));
        }

        [Fact]
        public void Create_PduWithTlv_TlvIsPreserved()
        {
            // A message longer than 254 bytes goes into the message_payload TLV.
            string longMessage = new string('A', 300);
            byte[] pdu = Serialize(new deliver_sm { Message = longMessage });

            SmppPdu parsed = SmppPdu.Create(new SmppByteStream(pdu));

            var deliver = Assert.IsType<deliver_sm>(parsed);
            Assert.Equal(longMessage, deliver.Message);
        }

        [Fact]
        public void Create_HeaderLengthBelowRequiredSize_ThrowsPduException()
        {
            byte[] buffer = new byte[SmppPdu.REQUIRED_SIZE];
            byte[] lengthBytes = BitConverter.GetBytes(8);
            buffer[0] = lengthBytes[3];
            buffer[1] = lengthBytes[2];
            buffer[2] = lengthBytes[1];
            buffer[3] = lengthBytes[0];

            Assert.Throws<PduException>(() => SmppPdu.Create(new SmppByteStream(buffer)));
        }

        [Fact]
        public void Create_TruncatedPdu_ThrowsIncompletePduException()
        {
            byte[] pdu = Serialize(new deliver_sm { Message = "test" });

            // Cut the buffer short of the declared command_length.
            byte[] truncated = new byte[pdu.Length - 5];
            Array.Copy(pdu, truncated, truncated.Length);

            Assert.Throws<IncompletePduException>(() => SmppPdu.Create(new SmppByteStream(truncated)));
        }

        [Fact]
        public void TlvParameter_LengthBeyondAvailableData_Throws()
        {
            // tag=0x0001, length=0xFFFF but no data follows.
            byte[] bytes = new byte[] { 0x00, 0x01, 0xFF, 0xFF };
            var tlv = new TlvParameter();

            Assert.Throws<TlvException>(() => tlv.GetFromStream(new SmppReader(new SmppByteStream(bytes))));
        }

        [Fact]
        public void TlvParameter_ValidTlv_ParsesTagAndData()
        {
            byte[] bytes = new byte[] { 0x14, 0x00, 0x00, 0x02, 0xAB, 0xCD };
            var tlv = new TlvParameter();

            tlv.GetFromStream(new SmppReader(new SmppByteStream(bytes)));

            Assert.Equal(0x1400, tlv.Tag);
            Assert.Equal(2, tlv.Length);
        }

        [Fact]
        public void AddVendorSpecificElements_MultipleValidTlvs_AddedExactlyOnce()
        {
            var pdu = new deliver_sm();
            var tlv1 = new TlvParameter(0x1400);
            var tlv2 = new TlvParameter(0x1401);
            var outOfRange = new TlvParameter(0x0001);

            pdu.AddVendorSpecificElements(tlv1, tlv2, outOfRange);

            Assert.Equal(2, pdu.GetOptionalElementCount(0x1400) + pdu.GetOptionalElementCount(0x1401));
            Assert.NotNull(pdu.GetOptionalElement(0x1400));
            Assert.NotNull(pdu.GetOptionalElement(0x1401));
            Assert.Null(pdu.GetOptionalElement(0x0001));
        }
    }

    public class SequenceNumberTests
    {
        [Fact]
        public async Task GetNextSequenceNumber_ConcurrentCalls_AreUnique()
        {
            const int threads = 8;
            const int callsPerThread = 2000;
            var results = new List<int>();
            var tasks = new Task[threads];

            for (int t = 0; t < threads; t++)
            {
                tasks[t] = Task.Run(() =>
                {
                    for (int i = 0; i < callsPerThread; i++)
                        lock (results) results.Add(SmppPdu.GetNextSequenceNumber());
                });
            }

            await Task.WhenAll(tasks);

            Assert.Equal(threads * callsPerThread, results.Count);
            Assert.Equal(threads * callsPerThread, new HashSet<int>(results).Count);
        }
    }

    public class BuildAckMessageTests
    {
        [Fact]
        public void BuildAckMessage_TextFieldContainsTheMessage()
        {
            DateTime submit = new DateTime(2026, 12, 22, 10, 39, 50);
            DateTime done = new DateTime(2026, 12, 22, 10, 40, 0);

            string ack = deliver_sm.BuildAckMessage("1234567890", 1, 1, submit, done, DeliveryStatus.DELIVERED, 0, "Wjedz na teren");

            Assert.Contains("id:1234567890", ack);
            Assert.Contains("stat:DELIVRD", ack);
            Assert.Contains("submit date:2612221039", ack);
            Assert.Contains("done date:2612221040", ack);
            Assert.Contains("text:Wjedz na teren", ack);
        }

        [Fact]
        public void BuildAckMessage_NullMessage_DoesNotThrow()
        {
            DateTime now = DateTime.UtcNow;

            string ack = deliver_sm.BuildAckMessage("1", 1, 1, now, now, DeliveryStatus.DELIVERED, 0, null);

            Assert.Contains("text:", ack);
        }
    }
}
