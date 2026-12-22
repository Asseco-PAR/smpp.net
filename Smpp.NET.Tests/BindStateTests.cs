using System;
using JulMar.Smpp;
using JulMar.Smpp.Esme;
using JulMar.Smpp.Pdu;
using JulMar.Smpp.Utility;
using Xunit;

namespace Smpp.NET.Tests
{
    /// <summary>
    /// Regresja na buga: bind_receiver_resp i bind_transceiver_resp ustawiały
    /// stan BoundTX zamiast BoundRX / BoundTRX.
    /// </summary>
    public class BindStateTests
    {
        [Fact]
        public void BindTransmitterResp_SetsBoundTxState()
        {
            var session = new EsmeSession("esme");
            var state = new EsmeConnectedSessionState(session);

            state.Process(new bind_transmitter_resp(1, StatusCodes.ESME_ROK));

            Assert.Equal(SmppBindStatus.BoundTx, session.BindStatus);
        }

        [Fact]
        public void BindReceiverResp_SetsBoundRxState()
        {
            var session = new EsmeSession("esme");
            var state = new EsmeConnectedSessionState(session);

            state.Process(new bind_receiver_resp(1, StatusCodes.ESME_ROK));

            Assert.Equal(SmppBindStatus.BoundRx, session.BindStatus);
        }

        [Fact]
        public void BindTransceiverResp_SetsBoundTrxState()
        {
            var session = new EsmeSession("esme");
            var state = new EsmeConnectedSessionState(session);

            state.Process(new bind_transceiver_resp(1, StatusCodes.ESME_ROK));

            Assert.Equal(SmppBindStatus.BoundTrx, session.BindStatus);
        }

        [Fact]
        public void BindRespWithErrorStatus_DoesNotChangeState()
        {
            var session = new EsmeSession("esme");
            var state = new EsmeConnectedSessionState(session);

            state.Process(new bind_transceiver_resp(1, StatusCodes.ESME_RINVPASWD));

            Assert.Equal(SmppBindStatus.Unknown, session.BindStatus);
        }
    }

    public class AsynchCallTests
    {
        [Fact]
        public void EndInvoke_DelegateThrows_ExceptionIsRethrown()
        {
            var ac = new AsynchCall(null, this);
            Func<int> throwing = () => throw new InvalidOperationException("boom");

            IAsyncResult ar = ac.BeginInvoke(throwing, null);

            var ex = Assert.Throws<InvalidOperationException>(() => ac.EndInvoke(ar));
            Assert.Equal("boom", ex.Message);
        }

        [Fact]
        public void EndInvoke_DelegateSucceeds_ReturnsValue()
        {
            var ac = new AsynchCall(null, this);
            Func<int> work = () => 42;

            IAsyncResult ar = ac.BeginInvoke(work, null);

            Assert.Equal(42, ac.EndInvoke(ar));
        }
    }
}
