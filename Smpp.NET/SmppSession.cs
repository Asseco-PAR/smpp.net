using JulMar.Smpp.Pdu;
using JulMar.Smpp.Utility;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading;

namespace JulMar.Smpp
{
    /// <summary>
    /// This represents the current bound status of our session
    /// </summary>
    public enum SmppBindStatus
    {
        /// <summary>
        /// The bind status is unknown
        /// </summary>
        Unknown,
        /// <summary>
        /// The bind status is unbound
        /// </summary>
        Unbound,
        /// <summary>
        /// The bind status is bound-receiver
        /// </summary>
        BoundRx,
        /// <summary>
        /// The bind status is bound-transmitter
        /// </summary>
        BoundTx,
        /// <summary>
        /// The bind status is bound transciever
        /// </summary>
        BoundTrx
    }

    /// <remarks>
    /// This class holds the event types used to fire events.
    /// </remarks>
    internal class EventType
    {
        /// <summary>
        /// Named key for an event type; the name shows up in diagnostics logging.
        /// </summary>
        private class NamedEvent
        {
            private readonly string name_;

            public NamedEvent(string name)
            {
                name_ = name;
            }

            public override string ToString()
            {
                return name_;
            }
        }

        private static object Named(string name)
        {
            return new NamedEvent(name);
        }

        internal static readonly object Error = Named("Error");
        internal static readonly object SessionConnected = Named("SessionConnected");
        internal static readonly object SessionDisconnected = Named("SessionDisconnected");
        internal static readonly object PreProcessPdu = Named("PreProcessPdu");
        internal static readonly object PostProcessPdu = Named("PostProcessPdu");
        internal static readonly object ReceivedUnknownPdu = Named("ReceivedUnknownPdu");
        internal static readonly object UnBind = Named("UnBind");
        internal static readonly object UnBound = Named("UnBound");
        internal static readonly object Bind = Named("Bind");
        internal static readonly object Bound = Named("Bound");
        internal static readonly object SubmitSm = Named("SubmitSm");
        internal static readonly object SubmitSmMulti = Named("SubmitSmMulti");
        internal static readonly object DataSm = Named("DataSm");
        internal static readonly object DeliverSm = Named("DeliverSm");
        internal static readonly object QuerySm = Named("QuerySm");
        internal static readonly object CancelSm = Named("CancelSm");
        internal static readonly object ReplaceSm = Named("ReplaceSm");
        internal static readonly object BroadcastSm = Named("BroadcastSm");
        internal static readonly object CancelBroadcastSm = Named("CancelBroadcastSm");
        internal static readonly object QueryBroadcastSm = Named("QueryBroadcastSm");
        internal static readonly object AddSub = Named("AddSub");
        internal static readonly object DelSub = Named("DelSub");
        internal static readonly object ModSub = Named("ModSub");
        internal static readonly object EnquireSub = Named("EnquireSub");
        internal static readonly object AddDl = Named("AddDl");
        internal static readonly object DelDl = Named("DelDl");
        internal static readonly object ModDl = Named("ModDl");
        internal static readonly object ListDls = Named("ListDls");
        internal static readonly object ViewDl = Named("ViewDl");
        internal static readonly object AlertNotification = Named("AlertNotification");
    }

    /// <remarks>
    /// This class is used to map sequence numbers back to the PDU and
    /// waiting handle for processing.
    /// </remarks>
    internal class PduSyncronizer
    {
        private ManualResetEvent doneEvent_ = new ManualResetEvent(false);
        private SmppPdu pduRequest = null;
        private SmppPdu pduResponse = null;
        private TimeSpan responseTimeout;
        private DateTime createdAt;

        /// <summary>
        /// Constructor for the PduSyncronizer
        /// </summary>
        /// <param name="pdu">PDU to wait on</param>
        /// <param name="responseTimeout">Time before request is droped</param>
        public PduSyncronizer(SmppPdu pdu, TimeSpan responseTimeout)
        {
            this.pduRequest = pdu;
            this.responseTimeout = responseTimeout;
            this.createdAt = DateTime.UtcNow;
        }

        /// <summary>
        /// Pdu request.
        /// </summary>
        /// <value>PDU</value>
        public SmppPdu PduRequest
        {
            get { return pduRequest; }
        }

        /// <summary>
        /// Pdu response.
        /// </summary>
        /// <value>PDU</value>
        public SmppPdu PduResponse
        {
            get { return pduResponse; }
            set { pduResponse = value; doneEvent_.Set(); }
        }

        /// <summary>
        /// Returns the UTC time this synchronizer was created.
        /// Used by the stale-entry reaper to detect zombie slots.
        /// </summary>
        public DateTime CreatedAt
        {
            get { return createdAt; }
        }

        /// <summary>
        /// Returns the response timeout configured for this request.
        /// </summary>
        public TimeSpan Timeout
        {
            get { return responseTimeout; }
        }

        /// <summary>
        /// Returns true if this entry has been waiting longer than 2x its timeout.
        /// </summary>
        public bool IsStale
        {
            get { return (DateTime.UtcNow - createdAt) > TimeSpan.FromTicks(responseTimeout.Ticks * 2); }
        }

        /// <summary>
        /// Waits for response to be set, or for timeout to expire
        /// </summary>
        /// <returns>True if response received, else false</returns>
        public bool WaitForResponse()
        {
            return doneEvent_.WaitOne(this.responseTimeout, false);
        }
    }

    /// <summary>
    /// This class represents a single P2P session between an ESME and an SMSC.  This class
    /// is shared between the server and client implementations; the server holds more than one session,
    /// the client is represented by a single session.
    /// </summary>
    public class SmppSession
    {
        private readonly ILogger _logger = SmppLogging.CreateLogger<SmppSession>();

        private SocketClient sock_ = null;
        private SmppSessionState state_ = null;

        private string mysid_ = "";
        private string peersid_ = "";
        private byte version_ = 0;
        private object tag_ = null;
        private TimeSpan responseTimeout;
        private int pendingRequestLimit;
        private Dictionary<int, PduSyncronizer> pendingRequests = new Dictionary<int, PduSyncronizer>();
        private const int DefaultResponseTimeout = 30;
        private const int DefaultPendingRequestLimit = 50;
        private System.Threading.Timer staleReaper_;

        private delegate unbind_resp UnbindDelegate();
        private delegate data_sm_resp SendDataDelegate(data_sm pdu);
        private delegate enquire_link_resp EnquireLinkDelegate();

        /// <summary>
        /// Event handler list exposed to derived types
        /// </summary>
        protected EventHandlerList eventMap_ = new EventHandlerList();

        #region Events

        /// <summary>
        /// This event is fired when the session connects to the SMSC.
        /// </summary>
        public event EventHandler<SmppEventArgs> OnSessionConnected
        {
            add { eventMap_.AddHandler(EventType.SessionConnected, value); }
            remove { eventMap_.RemoveHandler(EventType.SessionConnected, value); }
        }

        /// <summary>
        /// This event is fired when the session is disconnected.
        /// </summary>
        public event EventHandler<SmppEventArgs> OnSessionDisconnected
        {
            add { eventMap_.AddHandler(EventType.SessionDisconnected, value); }
            remove { eventMap_.RemoveHandler(EventType.SessionDisconnected, value); }
        }

        /// <summary>
        /// This event is fired when the Pdu is received prior to being processed.
        /// </summary>
        public event EventHandler<SmppEventArgs> OnPreProcessPdu
        {
            add { eventMap_.AddHandler(EventType.PreProcessPdu, value); }
            remove { eventMap_.RemoveHandler(EventType.PreProcessPdu, value); }
        }

        /// <summary>
        /// This event is fired for each sent Pdu prior to sending.
        /// </summary>
        public event EventHandler<SmppEventArgs> OnPostProcessPdu
        {
            add { eventMap_.AddHandler(EventType.PostProcessPdu, value); }
            remove { eventMap_.RemoveHandler(EventType.PostProcessPdu, value); }
        }

        /// <summary>
        /// This event is fired when a PDU exception occurs during processing.
        /// </summary>
        public event EventHandler<SmppEventArgs> OnError
        {
            add { eventMap_.AddHandler(EventType.Error, value); }
            remove { eventMap_.RemoveHandler(EventType.Error, value); }
        }

        /// <summary>
        /// This event is fired when the Pdu received is unknown.
        /// </summary>
        public event EventHandler<SmppEventArgs> OnReceivedUnknownPdu
        {
            add { eventMap_.AddHandler(EventType.ReceivedUnknownPdu, value); }
            remove { eventMap_.RemoveHandler(EventType.ReceivedUnknownPdu, value); }
        }

        /// <summary>
        /// This event is fired when an unbind() is received.
        /// </summary>
        public event EventHandler<SmppEventArgs> OnUnBind
        {
            add { eventMap_.AddHandler(EventType.UnBind, value); }
            remove { eventMap_.RemoveHandler(EventType.UnBind, value); }
        }

        /// <summary>
        /// This event is fired when the session has been unbound.
        /// </summary>
        public event EventHandler<SmppEventArgs> OnUnBound
        {
            add { eventMap_.AddHandler(EventType.UnBound, value); }
            remove { eventMap_.RemoveHandler(EventType.UnBound, value); }
        }

        #endregion

        #region Properties

        /// <summary>
        /// Specifies the time a request will wait for a response.
        /// </summary>
        public TimeSpan ResponseTimeout
        {
            get { return this.responseTimeout; }
            set { this.responseTimeout = value; }
        }

        /// <summary>
        /// Maximum number of pending requests
        /// </summary>
        public int PendingRequestLimit
        {
            get { return this.pendingRequestLimit; }
            set { this.pendingRequestLimit = value; }
        }

        /// <summary>
        /// The system_id returns a string identifing the ESME or SMSC system id associated
        /// with this session.  This is used by the peer end to uniquely identify the system.
        /// </summary>
        /// <value>System ID value</value>
        public string LocalSystemID
        {
            get { return mysid_; }
        }

        /// <summary>
        /// This property provides a user-item "tag" for the session.
        /// </summary>
        /// <value>System.Object</value>
        public object Tag
        {
            get { return tag_; }
            set { tag_ = value; }
        }

        /// <summary>
        /// The system_id returns a string identifing the ESME or SMSC system id associated
        /// with this session.  This is used by the peer end to uniquely identify the system.
        /// </summary>
        /// <value>System ID value</value>
        public string PeerSystemID
        {
            get { return peersid_; }
            set { peersid_ = value; }
        }

        /// <summary>
        /// This returns the version supported by this session
        /// </summary>
        /// <value>Smpp Version (SmppVersion value)</value>
        public byte SmppVersion
        {
            get { return version_; }
            set { version_ = value; }
        }

        /// <summary>
        /// This returns the peer IP address
        /// </summary>
        /// <value>IPAddress</value>
        public System.Net.IPAddress IPAddress
        {
            get
            {
                if (sock_ != null)
                    return sock_.Address;
                return new System.Net.IPAddress(0);
            }
        }

        /// <summary>
        /// This returns the port of the connected peer
        /// </summary>
        /// <value>Integer port</value>
        public int Port
        {
            get
            {
                if (sock_ != null)
                    return sock_.Port;
                return 0;
            }
        }

        /// <summary>
        /// This returns whether the session is bound up
        /// </summary>
        /// <value>True/False</value>
        public SmppBindStatus BindStatus
        {
            get { return CurrentState.BindStatus; }
        }

        /// <summary>
        /// This returns whether the session is bound
        /// </summary>
        /// <value>True/False</value>
        public bool IsBound
        {
            get
            {
                return (BindStatus != SmppBindStatus.Unbound &&
                          BindStatus != SmppBindStatus.Unknown);
            }
        }

        /// <summary>
        /// This returns whether the session socket is connected
        /// </summary>
        /// <value>True/False</value>
        public bool IsConnected
        {
            get
            {
                return this.sock_ != null ? this.sock_.IsConnected : false;
            }
        }

        /// <summary>
        /// This property provides access to the current session state which processes
        /// the commands for the session.
        /// </summary>
        /// <value></value>
        internal SmppSessionState CurrentState
        {
            get { return state_; }
            set { state_ = value; }
        }

        #endregion

        #region Constructors

        /// <summary>
        /// This constructor    creates a disconnected session.
        /// </summary>
        internal SmppSession(string sid)
        {
            this.mysid_ = sid;
            this.responseTimeout = TimeSpan.FromSeconds(DefaultResponseTimeout);
            this.pendingRequestLimit = DefaultPendingRequestLimit;
            StartStaleReaper();
        }

        /// <summary>
        /// This constructor creates a session from an existing (inbound) socket.
        /// </summary>
        /// <param name="socket">Socket</param>
        /// <param name="sid">System ID</param>
        internal SmppSession(SocketClient socket, string sid)
        {
            this.mysid_ = sid;
            this.responseTimeout = TimeSpan.FromSeconds(DefaultResponseTimeout);
            this.pendingRequestLimit = DefaultPendingRequestLimit;
            SetSocket(socket);
            StartStaleReaper();
        }

        #endregion

        #region EventHandlers

        /// <summary>
        /// This event handler processes an initial connection to a server (SMSC).
        /// It is not used for the server-side processing.
        /// </summary>
        /// <param name="sender">Socket</param>
        /// <param name="args">Arguments</param>
        protected virtual void OnStartSession(object sender, SocketEventArgs args)
        {
            FireEvent(EventType.SessionConnected, new SmppConnectEventArgs(((SocketEventArgs)args).Client.Address, this));
        }

        /// <summary>
        /// This event handler processes the disconnection of a connection.
        /// </summary>
        /// <param name="sender">Socket</param>
        /// <param name="args">Arguments</param>
        protected virtual void OnEndSession(object sender, SocketEventArgs args)
        {
            FireEvent(EventType.SessionDisconnected, new SmppDisconnectEventArgs(this, ((DisconnectEventArgs)args).Exception));
        }

        /// <summary>
        /// This method is called when a failure occurs on the socket layer.
        /// </summary>
        /// <param name="sender">Socket</param>
        /// <param name="args">Arguments</param>
        protected virtual void OnFailure(object sender, SocketEventArgs args)
        {
            FireEvent(EventType.SessionDisconnected, new SmppDisconnectEventArgs(this, ((DisconnectEventArgs)args).Exception));
            ((SocketClient)sender).Close(true);
        }

        /// <summary>
        /// This method is called when data is received from our socket.
        /// </summary>
        /// <remarks>
        /// The buffer may contain more than one PDU (the peer is free to coalesce multiple
        /// PDUs into a single TCP segment). Every complete PDU found in the buffer is
        /// processed; the number of bytes consumed is reported back via
        /// <see cref="ReadEventArgs.ConsumedBytes"/> so the socket layer can keep the
        /// remaining bytes for the next read instead of discarding them.
        /// </remarks>
        /// <param name="sender">The socket which sent the data</param>
        /// <param name="args">Socket data</param>
        protected virtual void OnReceiveData(object sender, SocketEventArgs args)
        {
            SocketClient socket = (SocketClient)sender;
            ReadEventArgs re = (ReadEventArgs)args;

            int consumed = FrameIncomingBuffer(re.Buffer, re.Length, pduBuffer => ProcessSinglePdu(pduBuffer, socket), out int nextReadSize);

            re.ConsumedBytes = consumed;
            re.AppendToBuffer = (re.Length - consumed) > 0;
            re.NextReadSize = nextReadSize;
        }

        /// <summary>
        /// Splits a raw receive buffer into individual PDUs and processes each of them.
        /// </summary>
        /// <param name="buffer">Buffer containing one or more (possibly partial) PDUs</param>
        /// <param name="count">Number of valid bytes in <paramref name="buffer"/></param>
        /// <param name="processPdu">Callback invoked with the exact bytes of each complete PDU</param>
        /// <param name="nextReadSize">Number of bytes still needed to complete the next PDU</param>
        /// <returns>Number of bytes consumed from the beginning of the buffer</returns>
        internal int FrameIncomingBuffer(byte[] buffer, int count, Action<byte[]> processPdu, out int nextReadSize)
        {
            int offset = 0;
            int needed = SmppPdu.REQUIRED_SIZE;

            while (true)
            {
                int available = count - offset;
                if (available < SmppPdu.REQUIRED_SIZE)
                {
                    needed = SmppPdu.REQUIRED_SIZE - available;
                    break;
                }

                // Get the DWORD at the current offset; this is the total size of the packet.
                int packetLength = BitConverter.ToInt32(new byte[] { buffer[offset + 3], buffer[offset + 2], buffer[offset + 1], buffer[offset] }, 0);
                _logger.LogDebug("Received raw SMPP data, length = {Length}, packetLength = {PacketLength}", count, packetLength);

                if (packetLength < SmppPdu.REQUIRED_SIZE)
                {
                    // Garbage header - skip it and try to re-synchronize on the next bytes.
                    _logger.LogWarning("Invalid PDU length {PacketLength} in incoming data - skipping {HeaderSize}-byte header", packetLength, SmppPdu.REQUIRED_SIZE);
                    offset += SmppPdu.REQUIRED_SIZE;
                    continue;
                }

                if (available < packetLength)
                {
                    // Incomplete PDU - wait for the missing bytes.
                    needed = packetLength - available;
                    break;
                }

                // Copy out exactly this PDU so the parser can never read past its
                // declared command_length into the bytes of the next coalesced PDU.
                byte[] pduBuffer = new byte[packetLength];
                Array.Copy(buffer, offset, pduBuffer, 0, packetLength);

                try
                {
                    processPdu(pduBuffer);
                }
                catch
                {
                    // Fatal error - the handler already closed the socket. Stop processing.
                    nextReadSize = SmppPdu.REQUIRED_SIZE;
                    return offset;
                }

                offset += packetLength;
            }

            nextReadSize = needed;
            return offset;
        }

        /// <summary>
        /// Parses and dispatches a single, complete PDU.
        /// </summary>
        /// <param name="pduBuffer">Buffer holding exactly one PDU (command_length bytes)</param>
        /// <param name="socket">Socket the PDU arrived on (used to close it on fatal errors)</param>
        private void ProcessSinglePdu(byte[] pduBuffer, SocketClient socket)
        {
            try
            {
                SmppPdu pdu = SmppPdu.Create(new SmppByteStream(pduBuffer));

                _logger.LogDebug("Parsed PDU: cmdId={CommandId}, seq={Sequence}, status={Status}", pdu.CommandId, pdu.SequenceNumber, pdu.Status);

                SmppPduReceivedEventArgs ea = new SmppPduReceivedEventArgs(this, pdu);
                FireEvent(EventType.PreProcessPdu, ea);

                PduSyncronizer sync = null;
                if (pdu is SmppResponse)
                {
                    if ((sync = FindAndRemoveWaitingPdu(pdu.SequenceNumber)) != null)
                    {
                        ((SmppResponse)pdu).OriginalRequest = (SmppRequest)sync.PduRequest;
                    }
                    else
                    {
                        // Skip this PDU only; the remaining bytes of the receive buffer
                        // are still processed by the framing loop.
                        _logger.LogWarning("Received response PDU with no matching request. seq={Sequence}", pdu.SequenceNumber);
                        return;
                    }
                }

                if (!ea.Handled)
                {
                    try
                    {
                        ProcessPdu(pdu);
                    }
                    catch (InvalidSmppStateException ex)
                    {
                        _logger.LogWarning(ex, "Invalid SMPP state while processing PDU. cmdId={CommandId}, seq={Sequence}", pdu.CommandId, pdu.SequenceNumber);

                        if (pdu.RequiresResponse)
                        {
                            SendPdu(new generic_nack(StatusCodes.ESME_RINVCMDID, pdu.SequenceNumber));
                        }
                    }
                }

                if (sync != null)
                {
                    sync.PduResponse = pdu;
                }
            }
            catch (PduException pduex)
            {
                SmppPdu pdu = (pduex.HasPDU) ? pduex.PDU : null;

                _logger.LogError(pduex, "PDU parsing/validation error. HasPdu={HasPdu}, cmdId={CommandId}, seq={Sequence}", pduex.HasPDU, pdu?.CommandId, pdu?.SequenceNumber);

                if (pdu != null && pdu.RequiresResponse)
                {
                    SendPdu(new generic_nack(StatusCodes.ESME_RINVCMDID, pdu.SequenceNumber));
                }
                FireEvent(EventType.Error, new SmppErrorEventArgs(this, pduex, pdu));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error while processing incoming SMPP data. Closing socket.");

                socket.Close(true);
                FireEvent(EventType.SessionDisconnected, new SmppDisconnectEventArgs(this, ex));
                throw;
            }
        }

        #endregion

        /// <summary>
        /// This method connects the session to the given socket instance.
        /// </summary>
        /// <param name="socket"></param>
        protected void SetSocket(SocketClient socket)
        {
            sock_ = socket;
            sock_.OnStartSession += OnStartSession;
            sock_.OnEndSession += OnEndSession;
            sock_.OnFailure += OnFailure;
            sock_.OnReceiveData += OnReceiveData;
        }

        /// <summary>
        /// This method is used to unbind our session synchronously.
        /// </summary>
        /// <returns>Unbind response PDU</returns>
        public unbind_resp UnBind()
        {
            unbind pdu = new unbind();
            unbind_resp response = null;
            PduSyncronizer sync = AddWaitingPdu(pdu);
            if (sync != null)
            {
                try
                {
                    if (IsBound && SendPdu(pdu))
                    {
                        if (sync.WaitForResponse())
                        {
                            response = sync.PduResponse as unbind_resp;
                            if (response == null)
                            {
                                response = new unbind_resp(pdu.SequenceNumber, sync.PduResponse.Status);
                            }
                        }
                        else
                        {
                            response = new unbind_resp(pdu.SequenceNumber, StatusCodes.ESME_RINVEXPIRY);
                        }
                    }
                    else
                    {
                        response = new unbind_resp(pdu.SequenceNumber, StatusCodes.ESME_RINVBNDSTS);
                    }
                }
                finally
                {
                    FindAndRemoveWaitingPdu(pdu.SequenceNumber);
                }
            }
            else
            {
                response = new unbind_resp(pdu.SequenceNumber, StatusCodes.ESME_RMSGQFUL);
            }

            return response;
        }

        /// <summary>
        /// This method is used to unbind from the session asynchronously.
        /// </summary>
        /// <returns></returns>
        public IAsyncResult BeginUnBind(AsyncCallback ac)
        {
            AsynchCall acr = new AsynchCall(ac, this);
            return acr.BeginInvoke(new UnbindDelegate(UnBind), null);
        }

        /// <summary>
        /// This completes the unbind and returns the response.
        /// </summary>
        /// <param name="ar">Original IAsynchResult from BeginUnbind</param>
        /// <returns>Unbind response</returns>
        public unbind_resp EndUnBind(IAsyncResult ar)
        {
            return (unbind_resp)AsynchCall.ProcessEndInvoke(ar);
        }

        /// <summary>
        /// This method sends an enquire link
        /// </summary>
        /// <returns></returns>
        public enquire_link_resp EnquireLink()
        {
            SmppPdu pdu = new enquire_link();
            enquire_link_resp response = null;
            PduSyncronizer sync = AddWaitingPdu(pdu);
            if (sync != null)
            {
                try
                {
                    if (IsBound && SendPdu(pdu))
                    {
                        if (sync.WaitForResponse())
                        {
                            response = sync.PduResponse as enquire_link_resp;
                            if (response == null)
                            {
                                response = new enquire_link_resp(pdu.SequenceNumber, sync.PduResponse.Status);
                            }
                        }
                        else
                        {
                            response = new enquire_link_resp(pdu.SequenceNumber, StatusCodes.ESME_RINVEXPIRY);
                        }
                    }
                    else
                    {
                        response = new enquire_link_resp(pdu.SequenceNumber, StatusCodes.ESME_RINVCMDID);
                    }
                }
                finally
                {
                    FindAndRemoveWaitingPdu(pdu.SequenceNumber);
                }
            }
            else
            {
                response = new enquire_link_resp(pdu.SequenceNumber, StatusCodes.ESME_RMSGQFUL);
            }

            return response;
        }

        /// <summary>
        /// This method is used to enquire the session asynchronously.
        /// </summary>
        /// <returns></returns>
        public IAsyncResult BeginEnquireLink(AsyncCallback ac)
        {
            AsynchCall acr = new AsynchCall(ac, this);
            return acr.BeginInvoke(new EnquireLinkDelegate(EnquireLink), null);
        }

        /// <summary>
        /// This completes the enquire and returns the response.
        /// </summary>
        /// <param name="ar">Original IAsynchResult from BeginUnbind</param>
        /// <returns>Enquire response</returns>
        public enquire_link_resp EndEnquireLink(IAsyncResult ar)
        {
            return (enquire_link_resp)AsynchCall.ProcessEndInvoke(ar);
        }

        /// <summary>
        /// This method sends a data_sm packet synchronously over to the peer.
        /// </summary>
        /// <param name="pdu">data_sm packet</param>
        /// <returns>data_sm response</returns>
        public data_sm_resp SendData(data_sm pdu)
        {
            data_sm_resp response = null;
            PduSyncronizer sync = AddWaitingPdu(pdu);
            if (sync != null)
            {
                try
                {
                    if (IsBound && SendPdu(pdu))
                    {
                        if (sync.WaitForResponse())
                        {
                            response = sync.PduResponse as data_sm_resp;
                            if (response == null)
                            {
                                response = new data_sm_resp(pdu.SequenceNumber, sync.PduResponse.Status);
                            }
                        }
                        else
                        {
                            response = new data_sm_resp(pdu.SequenceNumber, StatusCodes.ESME_RINVEXPIRY);
                        }
                    }
                    else
                    {
                        response = new data_sm_resp(pdu.SequenceNumber, StatusCodes.ESME_RDELIVERYFAILURE);
                    }
                }
                finally
                {
                    FindAndRemoveWaitingPdu(pdu.SequenceNumber);
                }
            }
            else
            {
                response = new data_sm_resp(pdu.SequenceNumber, StatusCodes.ESME_RMSGQFUL);
            }

            return response;
        }

        /// <summary>
        /// This method invokes the SendData method asynchronously
        /// </summary>
        /// <param name="pdu">data_sm PDU to send</param>
        /// <param name="ac">Asynch callback</param>
        /// <returns>IAsyncResult interface for monitoring</returns>
        public IAsyncResult BeginSendData(data_sm pdu, AsyncCallback ac)
        {
            AsynchCall acr = new AsynchCall(ac, this);
            return acr.BeginInvoke(new SendDataDelegate(SendData), new object[] { pdu });
        }

        /// <summary>
        /// This method retrieves the result of an asynchronous SendData method call
        /// </summary>
        /// <param name="ar">Result from BeginSendData</param>
        /// <returns>Result packet</returns>
        public data_sm_resp EndSendData(IAsyncResult ar)
        {
            return (data_sm_resp)AsynchCall.ProcessEndInvoke(ar);
        }

        /// <summary>
        /// This method allows the user to send a generic_nak packet
        /// </summary>
        /// <param name="seq">Sequence number</param>
        /// <param name="status">Status code</param>
        /// <returns>True/False</returns>
        public bool SendNak(int seq, int status)
        {
            return SendPdu(new generic_nack(status, seq));
        }

        /// <summary>
        /// This method is used to process a PDU
        /// </summary>
        /// <param name="pdu">PDU</param>
        protected void ProcessPdu(SmppPdu pdu)
        {
            // Dispatch using the intermediate PduHandler class which will correctly
            // cast the base Pdu into a concrete type and invoke the proper method for
            // the passed state object.
            if (!PduHandler.Dispatch(state_, pdu))
            {
                // Unrecognized PDU received from partner; notify handler.
                FireEvent(EventType.ReceivedUnknownPdu, new SmppEventArgs(this, pdu));
            }
        }

        /// <summary>
        /// Serializes access to the socket send path. The session may send PDUs from
        /// multiple threads (e.g. submit_sm from the service thread and deliver_sm_resp
        /// from the receive thread); without the lock a partial send of one PDU could
        /// be interleaved with another PDU.
        /// </summary>
        private readonly object sendLock_ = new object();

        /// <summary>
        /// This method sends a PDU on the socket session
        /// </summary>
        /// <param name="pdu"></param>
        /// <returns></returns>
        internal bool SendPdu(SmppPdu pdu)
        {
            if (sock_ == null || !sock_.IsConnected)
            {
                _logger.LogWarning("Attempt to send PDU when socket is not connected. cmdId={CommandId}, seq={Sequence}", pdu.CommandId, pdu.SequenceNumber);
                return false;
            }

            try
            {
                FireEvent(EventType.PostProcessPdu, new SmppEventArgs(this, pdu));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in PostProcessPdu event handlers. cmdId={CommandId}, seq={Sequence}", pdu.CommandId, pdu.SequenceNumber);
            }

            try
            {
                SmppByteStream bs = new SmppByteStream();
                lock (sendLock_)
                {
                    pdu.Serialize(new SmppWriter(bs, this.version_));
                    sock_.Send(bs.GetBuffer());
                }

                _logger.LogDebug("Sending PDU. cmdId={CommandId}, seq={Sequence}, status={Status}", pdu.CommandId, pdu.SequenceNumber, pdu.Status);
                return true;
            }
            catch (System.Net.Sockets.SocketException ex)
            {
                _logger.LogError(ex, "Socket error while sending PDU. cmdId={CommandId}, seq={Sequence}", pdu.CommandId, pdu.SequenceNumber);

                sock_.Close(true);
                FireEvent(EventType.SessionDisconnected, new SmppDisconnectEventArgs(this, ex));
                return false;
            }
        }

        /// <summary>
        /// This closes the connection and releases the session.
        /// </summary>
        public virtual void Close()
        {
            if (sock_ != null)
                sock_.Close();
            FireEvent(EventType.SessionDisconnected, new SmppEventArgs(this));
        }

        /// <summary>
        /// This method fires the unbind event
        /// </summary>
        /// <param name="ea">Event parameters</param>
        /// <param name="eventType">Event arguments data structure</param>
        /// <returns>True/False whether an event was raised</returns>
        internal virtual bool FireEvent(object eventType, SmppEventArgs ea)
        {
            EventHandler<SmppEventArgs> evt = (EventHandler<SmppEventArgs>)eventMap_[eventType];
            if (evt != null)
            {
                try
                {
                    evt(this, ea);
                }
                catch (Exception ex)
                {
                    // Never let a handler exception break the session, but do not
                    // swallow it silently either - log it for diagnostics.
                    _logger.LogError(ex, "Unhandled exception in event handler for event {EventType}", eventType);
                }
                return true;
            }
            return false;
        }

        /// <summary>
        /// This adds a PDU to our waiting list.
        /// </summary>
        /// <param name="pdu">PDU</param>
        /// <returns>True/False</returns>
        internal PduSyncronizer AddWaitingPdu(SmppPdu pdu)
        {
            lock (this.pendingRequests)
            {
                if (this.pendingRequests.Count < this.pendingRequestLimit)
                {
                    PduSyncronizer sync = new PduSyncronizer(pdu, ResponseTimeout);
                    this.pendingRequests.Add(pdu.SequenceNumber, sync);
                    return sync;
                }
            }
            return null;
        }

        /// <summary>
        /// This locates and removes a PduSyncronizer.
        /// </summary>
        /// <param name="seqNum">Sequence number to locate</param>
        /// <returns>PduSyncronizer in question</returns>
        internal PduSyncronizer FindAndRemoveWaitingPdu(int seqNum)
        {
            PduSyncronizer sync = null;
            lock (this.pendingRequests)
            {
                if (this.pendingRequests.ContainsKey(seqNum))
                {
                    sync = this.pendingRequests[seqNum];
                    this.pendingRequests.Remove(seqNum);
                }
            }
            return sync;
        }

        /// <summary>
        /// Removes all pending request entries that have been waiting longer than
        /// twice their configured response timeout. Called automatically by the
        /// background reaper timer and can also be called manually.
        /// </summary>
        /// <returns>Number of stale entries removed</returns>
        public int PurgeStaleRequests()
        {
            List<int> staleKeys = new List<int>();
            lock (this.pendingRequests)
            {
                foreach (var kv in this.pendingRequests)
                {
                    if (kv.Value.IsStale)
                        staleKeys.Add(kv.Key);
                }
                foreach (int key in staleKeys)
                    this.pendingRequests.Remove(key);
            }
            return staleKeys.Count;
        }

        /// <summary>
        /// Removes all pending request entries regardless of age.
        /// Use after a connection reset or when you need to force-clear the queue.
        /// </summary>
        public void ClearPendingRequests()
        {
            lock (this.pendingRequests)
            {
                this.pendingRequests.Clear();
            }
        }

        /// <summary>
        /// Returns the current number of pending request slots in use.
        /// </summary>
        public int PendingRequestCount
        {
            get { lock (this.pendingRequests) { return this.pendingRequests.Count; } }
        }

        /// <summary>
        /// Starts a background timer that periodically purges stale pending requests.
        /// Runs every ResponseTimeout interval.
        /// </summary>
        private void StartStaleReaper()
        {
            int intervalMs = (int)this.responseTimeout.TotalMilliseconds;
            if (intervalMs <= 0) intervalMs = 30000;
            staleReaper_ = new System.Threading.Timer(
                _ => PurgeStaleRequests(),
                null,
                intervalMs,
                intervalMs);
        }

        /// <summary>
        /// Overrides the base.ToString method
        /// </summary>
        /// <returns>String</returns>
        public override string ToString()
        {
            return string.Format("{0}: {1} running Smpp {2}",
                PeerSystemID, IPAddress, SmppVersion);
        }
    }
}
