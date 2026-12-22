# Changelog
 
All notable changes to this fork will be documented in this file.
 
This is a fork of [markjulmar/smpp.net](https://github.com/markjulmar/smpp.net)
(last upstream commit: `51bad848b658fe42e7f427a85dcc1e6a0ab6f9bf`, MIT License). Changes made
downstream of that point are documented below.

## [1.2.2] - 2026-12-22
### Fixed
- **PDU framing: PDUs coalesced into a single TCP read are no longer lost.** Previously only the
  first PDU of a receive buffer was parsed and the remaining bytes were silently discarded. This
  caused missing `deliver_sm` delivery receipts and spurious `submit_sm_resp` / `enquire_link_resp`
  timeouts whenever the peer sent multiple PDUs in one TCP segment. The session now frames the
  buffer in a loop and the socket layer keeps the unconsumed remainder (`ReadEventArgs.ConsumedBytes`).
- PDU parsing is bounded by the declared `command_length`: TLVs of one PDU are never read from the
  bytes of the next coalesced PDU. TLV lengths are treated as unsigned and validated against the
  available data.
- `SmppPdu.Create` validates the header length (values below 16 raise `PduException`).
- PDU sequence numbers are generated with `Interlocked.Increment` - concurrent sends could produce
  duplicate sequence numbers and break request/response correlation.
- A response PDU without a matching request no longer aborts processing of the rest of the buffer.
- Invalid (garbage) PDU headers are skipped with a warning and framing resynchronizes on the next PDU.
- `SocketClient.Close` always releases the socket handle now; a graceful close previously leaked a
  handle on every disconnect (e.g. every SMPP reconnect).
- Socket sends are serialized with a lock - a `deliver_sm_resp` sent from the receive thread could
  otherwise interleave with a `submit_sm` sent from another thread on a partial write.
- Exceptions thrown by event handlers are logged instead of being swallowed silently
  (event types got readable names for diagnostics).
- `EsmeConnectedSessionState`: `bind_receiver_resp` / `bind_transceiver_resp` now set the
  `BoundRx` / `BoundTrx` states (previously both set `BoundTx`).
- Exceptions from `Begin*`/`EndInvoke` async wrappers are captured on the worker thread and
  rethrown by `EndInvoke` instead of crashing the process.
- `deliver_sm.BuildAckMessage`: the `text:` field now contains the message (it duplicated the
  submit date) and the timestamps use the 24-hour clock.
- `AddVendorSpecificElements` no longer duplicates TLVs when more than one parameter is passed.
- Socket error logging no longer dereferences a disposed socket (`SafeRemoteEndPoint`).

### Added
- `Smpp.NET.Tests` test project: PDU framing, parsing bounds, sequence numbers, bind state machine,
  async wrappers and a loopback ESME<->SMSC integration test (bind -> submit -> delivery receipt).

---

## [1.2.1] - 2026-04-27
### Fixed
- Late SMPP responses no longer crash the session. When a response arrives after its request was already timed out or purged,
  the response is silently discarded instead of throwing SmppException and closing the socket.

---

## [1.2.0] - 2026-04-16
### Fixed
- Pending request slots are now always released via try/finally, preventing zombie entries when SendPdu or WaitForResponse throws.
- PendingRequestLimit property now actually controls the limit (was comparing against hardcoded constant of 10).
- SmscSession.DeliverSm: added missing null check and WaitForResponse.

### Added
- Background stale-entry reaper timer (purges zombies older than 2x timeout).
- ClearPendingRequests() method for manual queue reset.
- PendingRequestCount property for diagnostics.

### Changed
- Default pending request limit raised from 10 to 50.

---

## [1.1.0] - 2026-04-16
### Added
- `Utility/EncodingHelper.cs` - maps SMPP `DataEncoding` values to
  `System.Text.Encoding` instances (`UCS2`/`BigEndianUnicode`,`IA5`/`ASCII`, `CYRLLIC`/`ISO-8859-5`, `SMSC_DEFAULT`/`ISO-8859-1` for backwards compatibility, etc.).
- `DataCoding` property on `short_message` and `message_payload` elements,
  so they know which encoding to use when serialising/deserialising.
- `message_payload.SetText(string, DataEncoding)` convenience helper.

### Changed
- `SmppOctetString.AddToStream` and `GetFromStream` are now `virtual` so that `short_message` can override them.
- `submit_sm` / `submit_sm_multi` / `deliver_sm` / `broadcast_sm` / `data_sm` propagate their `data_coding` to the backing `msg_` / `msgPayload_` elements before serialisation and after deserialisation.
- The short/long-message branching in the `Message` setter now uses the encoded byte count in the selected encoding, not `string.Length`.

## [1.0.0] - 2026-03-25
### Changed
- Migration of the SMPP library to .NETStandard 2.0 framework 