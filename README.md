# ATAPI.NET

Managed .NET library for the Microsoft Telephony API (TAPI) 2.x on Windows.

This is a maintained fork of [markjulmar/atapi.net](https://github.com/markjulmar/atapi.net) by Mark Smith. ATAPI has been around for a long time and does its job well: a thin wrapper over TAPI that lets you enumerate lines, place and answer calls and follow call states from .NET. The original repository has not seen changes since 2024 and several reported issues are still open. We use ATAPI in production for caller identification and dialing, ran into some of those issues ourselves and fixed them here. If you know TAPI, you already know this library. The compiled help file `ATAPI.chm` from the original project still applies.

## Installation

```
dotnet add package ParoIT.Atapi
```

The package contains a single AnyCPU assembly for .NET Framework 4.8. It replaces the separate `ATAPI`, `ATAPI.X64`, `ATAPI.X86` and `ATAPI.ARM64` packages; their builds only differed in the platform target.

Namespace (`JulMar.Atapi`), assembly name and strong name key are unchanged, so existing code compiles as before. The assembly is Authenticode signed, which helps where application control policies block unsigned DLLs.

## Changes compared to upstream

### Threading and events

- TAPI messages are now handled in the order TAPI sends them. Previously every message went through `Delegate.BeginInvoke` on the thread pool, so a `LINE_CALLSTATE` could overtake the `LINE_APPNEWCALL` of the same call, and IDLE states got lost now and then.
- One worker thread retrieves the messages. Replies to asynchronous requests are completed right there; everything else goes to a single dispatcher thread that also raises the events. A busy event handler can no longer block a synchronous call like `MakeCall`, and the UI thread is never used to wait for TAPI ([#43](https://github.com/markjulmar/atapi.net/issues/43)).
- No more `Delegate.BeginInvoke`, which is not supported on .NET Core ([#34](https://github.com/markjulmar/atapi.net/issues/34)).
- Every event handler runs in its own try/catch. Exceptions are reported through the new `TapiManager.UnhandledError` event and written to `System.Diagnostics.Trace` instead of being swallowed or taking down the message loop.
- `Shutdown` is thread-safe and can be called more than once, also after a failed `Initialize`. No events are raised after it returns.

### Calls

- `TapiCall.CallsMap` no longer throws "An item with the same key has already been added". A call object is found or created under one lock, and objects left over from a reused handle value are retired ([#40](https://github.com/markjulmar/atapi.net/issues/40)).
- No `ObjectDisposedException` when a call handle was already closed, for example during `MakeCall` ([#29](https://github.com/markjulmar/atapi.net/issues/29), [#36](https://github.com/markjulmar/atapi.net/issues/36)).
- Functions that return call handles asynchronously (`MakeCall`, `Pickup`, `Unpark`, `SetupConference`, `SetupTransfer` and others) now use an unmanaged buffer. TAPI writes the handle when `LINE_REPLY` arrives, which used to be into a stack frame that might already be gone.
- Synchronous wrappers wait at most 30 seconds for `LINE_REPLY` and then throw a `TapiException`, instead of waiting forever if the reply came in before the request was registered.
- `Deallocate` is idempotent and also runs when something before it failed, so call handles do not leak.
- `CancelGenerateDigits` and `CancelGenerateTone` checked their condition the wrong way round and never cancelled anything.

### Lines, phones and devices

- `Ringing`, `LineChanged` and `AddressChanged` events fire again on lines that reject some of the requested status messages. The return code of `lineSetStatusMessages` is now checked, and the call is retried with the states the device reports ([#37](https://github.com/markjulmar/atapi.net/issues/37)).
- A single faulty line or phone device no longer makes `Initialize` fail; it is skipped and reported through `UnhandledError`.
- New constructor parameter `initializePhones` to skip phone devices entirely, useful when only lines are needed and a phone driver misbehaves.
- The device class list is parsed correctly (it was read byte by byte with an off-by-one at the end of the buffer).
- Phones without a display no longer throw `NullReferenceException` on `PHONE_STATE`.

### Marshalling and x64

- TAPI handles and message parameters are converted with explicit 32-bit semantics. Error codes such as `0x8000004B` used to cause `OverflowException` on x64 or were read as positive numbers.
- `LINECALLPARAMS` carries its variable parts inline after the structure, as TAPI expects, and in Unicode for the W functions. Before, the offset pointed to a buffer that had already been freed.
- Fixed P/Invoke signatures: `phoneGetHookSwitch` (was declared as `phoneGetGain`), `phoneGetID` (entry point `phoneGetHookIDW` does not exist), `lineSetCallParams`, `lineOpen`, `lineGatherDigits`.
- Unicode strings are decoded as Unicode; `GetString` checks its bounds properly.
- `LINECALLSTATUS.tStateEntryTime` is a `SYSTEMTIME` (16 bytes), not an OLE date.
- Exception messages show the TAPI error as 32-bit hex.
- Includes the `ForwardingInformation` fix for TAPI versions before 3.1 ([#20](https://github.com/markjulmar/atapi.net/issues/20)).

## Behaviour you may notice when upgrading

- Events are raised on the TAPI dispatcher thread, one after another. If you update UI controls from a handler, marshal to the UI thread as before (`Control.BeginInvoke`, `SynchronizationContext`). Don't block the handler waiting for the UI thread; post instead.
- A synchronous call that gets no reply within 30 seconds now throws instead of hanging.
- Subscribe to `TapiManager.UnhandledError` to see what used to disappear silently.

## Testing

The changes were tested on Windows 11 x64 with a SIP PBX TAPI service provider (TAPI 2.0): enumerating lines, dialing, incoming calls with and without caller ID, answered and missed calls, repeated shutdown. The sample applications under `src/test` build against the library. We have no hardware for phone devices or modems; feedback on those is welcome.

## Building

```
dotnet build src/src/Atapi.csproj -c Release
```

To build the sample applications as well, open `src/Atapi.sln` in Visual Studio.

## Contributing

Issues and pull requests are welcome. Where a fix belongs in the original project, we are happy to offer it upstream as well.

## License

MIT, see [LICENSE](LICENSE). Original work Copyright (c) 2005-2024 JulMar Technology, Inc. Changes Copyright (c) 2026 paro IT GmbH, Leipzig. This fork is not affiliated with JulMar Technology.
