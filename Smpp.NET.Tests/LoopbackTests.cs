using System;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using JulMar.Smpp;
using JulMar.Smpp.Elements;
using JulMar.Smpp.Esme;
using JulMar.Smpp.Pdu;
using JulMar.Smpp.Smsc;
using JulMar.Smpp.Utility;
using Xunit;

namespace Smpp.NET.Tests
{
    /// <summary>
    /// Test integracyjny na gnieździe loopback: pełny cykl bind_transceiver ->
    /// submit_sm -> deliver_sm (raport doręczenia) -> deliver_sm_resp.
    /// Weryfikuje, że poprawki kadrowania nie zepsuły normalnego przepływu.
    /// </summary>
    public class LoopbackTests : IDisposable
    {
        private readonly SmppServer _server;
        private readonly EsmeSession _esme;
        private readonly int _port;
        private readonly ConcurrentQueue<deliver_sm> _received = new ConcurrentQueue<deliver_sm>();
        private readonly ManualResetEventSlim _submitReceived = new ManualResetEventSlim(false);
        private volatile SmscSession _smscSession;

        public LoopbackTests()
        {
            _port = GetFreePort();

            _server = new SmppServer("MOCK");
            _server.OnNewSession += OnNewSession;
            _server.StartServer(IPAddress.Loopback, _port);

            _esme = new EsmeSession("esme") { SmppVersion = SmppVersion.SMPP_V34 };
            _esme.OnDeliverSm += (s, ea) =>
            {
                if (ea.PDU is deliver_sm deliver)
                    _received.Enqueue(deliver);
            };
        }

        public void Dispose()
        {
            try { _esme?.UnBind(); } catch { }
            try { _esme?.Close(); } catch { }
            try { SocketManager.StopServer(_port); } catch { }
        }

        private void OnNewSession(object sender, SmppEventArgs ea)
        {
            SmscSession session = (SmscSession)((SmppConnectEventArgs)ea).Session;
            session.OnBind += (s, bea) =>
            {
                if (bea.PDU is bind_transceiver)
                    ((bind_transceiver_resp)bea.ResponsePDU).InterfaceVersion = SmppVersion.SMPP_V34;
            };
            session.OnSubmitSm += (s, sea) =>
            {
                submit_sm_resp resp = (submit_sm_resp)sea.ResponsePDU;
                resp.MessageID = "1001";
                _smscSession = (SmscSession)sea.Session;
                _submitReceived.Set();
            };
        }

        [Fact]
        public void BindSubmitAndDeliveryReceipt_FullFlowSucceeds()
        {
            ConnectWithRetry();
            Assert.Equal(StatusCodes.ESME_ROK, BindTransceiver().Status);

            // 1. submit_sm -> submit_sm_resp
            submit_sm submit = new submit_sm
            {
                SourceAddress = new address(TypeOfNumber.ALPHANUMERIC, NumericPlanIndicator.UNKNOWN, "SYSTEM"),
                DestinationAddress = new address(TypeOfNumber.INTERNATIONAL, NumericPlanIndicator.E164, "486001002003"),
                Message = "Wjedz na teren przej",
            };
            submit_sm_resp submitResp = _esme.SubmitSm(submit);
            Assert.Equal(StatusCodes.ESME_ROK, submitResp.Status);
            Assert.Equal("1001", submitResp.MessageID);
            Assert.True(_submitReceived.Wait(TimeSpan.FromSeconds(5)), "SMSC did not receive submit_sm");

            // 2. SMSC sends two delivery receipts back to back
            SmscSession smsc = _smscSession;
            Assert.NotNull(smsc);
            Assert.NotNull(smsc.DeliverSm(BuildReceipt("1", "DELIVRD")));
            Assert.NotNull(smsc.DeliverSm(BuildReceipt("2", "DELIVRD")));

            // 3. ESME receives both deliver_sm PDUs (and auto-responds, which is what
            //    DeliverSm waits for - a non-null response proves the round trip).
            Assert.True(SpinWait.SpinUntil(() => _received.Count >= 2, TimeSpan.FromSeconds(10)),
                $"Expected 2 delivery receipts, got {_received.Count}");
        }

        private void ConnectWithRetry()
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    _esme.Connect("127.0.0.1", _port);
                    return;
                }
                catch (SocketException) when (attempt < 25)
                {
                    Thread.Sleep(200); // listener thread may not be accepting yet
                }
            }
        }

        private bind_transceiver_resp BindTransceiver()
        {
            var bind = new bind_transceiver("esme", "pwd", "", new interface_version(SmppVersion.SMPP_V34), new address_range());
            return _esme.BindTransceiver(bind);
        }

        private static deliver_sm BuildReceipt(string messageId, string status)
        {
            var esm = new esm_class(MessagingMode.DEFAULT_MODE, MessageType.SMSC_DELIVERY_RCPT);
            return new deliver_sm(
                "",
                new address(TypeOfNumber.INTERNATIONAL, NumericPlanIndicator.E164, "486001002003"),
                new address(TypeOfNumber.ALPHANUMERIC, NumericPlanIndicator.UNKNOWN, "SYSTEM"),
                esm,
                0,
                MessagePriority.NORMAL,
                new SmppTime(),
                new SmppTime(),
                new registered_delivery(),
                false,
                DataEncoding.SMSC_DEFAULT,
                0,
                $"id:{messageId} sub:001 dlvrd:001 submit date:2612221039 done date:2612221040 stat:{status} err:000 text:Wjedz na teren");
        }

        private static int GetFreePort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                return ((IPEndPoint)listener.LocalEndpoint).Port;
            }
            finally
            {
                listener.Stop();
            }
        }
    }
}
