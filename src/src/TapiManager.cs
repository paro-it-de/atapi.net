// TapiManager.cs
//
// This is a part of the TAPI Applications Classes .NET library (ATAPI)
//
// Copyright (c) 2005-2018 JulMar Technology, Inc.
// Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated 
// documentation files (the "Software"), to deal in the Software without restriction, including without limitation 
// the rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and 
// to permit persons to whom the Software is furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in all copies or substantial portions of the Software.
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO 
// THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS 
// OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR 
// OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.
// Modified by paro IT GmbH, 2026: single dispatcher thread (message order), race-free replies, thread-safe idempotent Shutdown, broken devices skipped, UnhandledError event, callback cookies instead of function pointers

using System;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using JulMar.Atapi.Interop;
using System.Globalization;

[assembly: System.Security.AllowPartiallyTrustedCallers]

namespace JulMar.Atapi
{
    /// <summary>
    /// Event arguments for <see cref="TapiManager.UnhandledError"/>.
    /// </summary>
    public sealed class TapiErrorEventArgs : EventArgs
    {
        internal TapiErrorEventArgs(Exception exception, string context)
        {
            Exception = exception;
            Context = context ?? string.Empty;
        }

        /// <summary>
        /// The exception which was caught by the library.
        /// </summary>
        public Exception Exception { get; private set; }

        /// <summary>
        /// Where it happened, e.g. the TAPI message ("LINE_CALLSTATE"), the event ("NewCall") or "AsyncCallback".
        /// </summary>
        public string Context { get; private set; }
    }

	/// <summary>
	/// The TapiManager class is the starting point for the library.  It does the initial negotiation with TAPI
    /// and maintains the list of lines which can be worked with.
	/// </summary>
    /// <remarks>
    /// Threading model: one worker thread retrieves the TAPI messages (lineGetMessage/phoneGetMessage).
    /// LINE_REPLY/PHONE_REPLY and the digit/tone completions are handled directly on that thread - they only
    /// complete pending requests, so a synchronous call (e.g. MakeCall from the UI thread or from inside an event
    /// handler) can never be blocked by a busy event handler. All other messages are processed strictly in order
    /// on one dispatcher thread, which also raises all events. Each event handler is called in its own try/catch;
    /// exceptions are reported through <see cref="UnhandledError"/>.
    /// </remarks>
	public sealed class TapiManager : IDisposable
    {
        /// <summary>
        /// Upper bound for internal synchronous waits on LINE_REPLY/PHONE_REPLY (MakeCall, Pickup, ...).
        /// </summary>
        internal const int SyncRequestTimeoutMilliseconds = 30000;
        /// <summary>
        /// LINE_CALLSTATE for a not (yet) known call is kept this long. Longer than the sync timeout
        /// so the states of a call created by a slow MakeCall are not lost.
        /// </summary>
        private const int PendingCallStateLifetimeSeconds = 35;
        private const int MaxPendingCallStateMessages = 1000;
        private const int EarlyReplyLifetimeSeconds = 120;
        /// <summary>
        /// Internal marker for the dispatcher queue: "a call object was created, replay queued LINE_CALLSTATEs".
        /// </summary>
        private const TapiEvent DrainPendingCallStatesMarker = (TapiEvent)(-1);

	    private readonly string _appName;
        private readonly bool _initializePhones;
        private readonly int _requestedVersion;
        private HTLINEAPP _hTapiLine = new HTLINEAPP();
        private HTPHONEAPP _hTapiPhone = new HTPHONEAPP();
        private int _lineVersion;
        private int _phoneVersion;
        private int _nextId = -1;
        private int _nextCookie;
        private readonly object _stateLock = new object();
        private readonly object _deviceLock = new object();
        private readonly List<TapiLine> _lineArray = new List<TapiLine>();
        private readonly List<TapiPhone> _phoneArray = new List<TapiPhone>();
        private readonly Dictionary<int, TapiLine> _linesByCookie = new Dictionary<int, TapiLine>();
        private readonly Dictionary<int, TapiPhone> _phonesByCookie = new Dictionary<int, TapiPhone>();
        private readonly ManualResetEvent _evtReceivedLineEvent = new ManualResetEvent(false);
        private readonly ManualResetEvent _evtReceivedPhoneEvent = new ManualResetEvent(false);
        private readonly ManualResetEvent _evtStop = new ManualResetEvent(false);
        private Thread _workerThread;
        private Thread _dispatcherThread;
        private readonly Queue<LINEMESSAGE> _dispatchQueue = new Queue<LINEMESSAGE>();
        private bool _dispatcherStop;
        private volatile bool _shutdown = true;
        private readonly object _requestLock = new object();
        private readonly Dictionary<int, PendingTapiRequest> _requests = new Dictionary<int, PendingTapiRequest>();
        private readonly Dictionary<int, Tuple<DateTime, long>> _earlyReplies = new Dictionary<int, Tuple<DateTime, long>>();
        private readonly List<TapiProvider> _providers = new List<TapiProvider>();
        private readonly List<Tuple<DateTime, LINEMESSAGE>> _pendingCallStateMessages = new List<Tuple<DateTime, LINEMESSAGE>>();
        private LocationInformation _locInfo;

        /// <summary>
        /// This event is raised when TAPI requires a reinitialization
        /// </summary>
        public event EventHandler ReinitRequired;
        /// <summary>
        /// This event is raised when TAPI indicates a new line is present
        /// </summary>
        public event EventHandler<LineAddedEventArgs> LineAdded;
        /// <summary>
        /// This event is raised when TAPI indicates a line has been dynamically removed from the system.
        /// </summary>
        public event EventHandler<LineRemovedEventArgs> LineRemoved;
        /// <summary>
        /// This event is raised when a new call is presented on any line.
        /// </summary>
        public event EventHandler<NewCallEventArgs> NewCall;
        /// <summary>
        /// This event is raised when a call on this address changes state
        /// </summary>
        public event EventHandler<CallStateEventArgs> CallStateChanged;
        /// <summary>
        /// This event is raised when the information associated with a call changes
        /// </summary>
        public event EventHandler<CallInfoChangeEventArgs> CallInfoChanged;
        /// <summary>
        /// This event is raised when an address on this line changes
        /// </summary>
        public event EventHandler<AddressInfoChangeEventArgs> AddressChanged;
        /// <summary>
        /// This event is raised when the status or capabilities of the line has changed.
        /// </summary>
        public event EventHandler<LineInfoChangeEventArgs> LineChanged;
        /// <summary>
        /// This event is raised when the line is ringing.
        /// </summary>
        public event EventHandler<RingEventArgs> LineRinging;
        /// <summary>
        /// This event is raised when TAPI indicates a new phone is present
        /// </summary>
        public event EventHandler<PhoneAddedEventArgs> PhoneAdded;
        /// <summary>
        /// This event is raised when TAPI indicates a phone has been dynamically removed from the system.
        /// </summary>
        public event EventHandler<PhoneRemovedEventArgs> PhoneRemoved;
        /// <summary>
        /// This event is raised for every exception the library catches while processing TAPI messages, while calling
        /// an event handler of the application, inside an AsyncCallback, or when a device cannot be initialized.
        /// It is raised on the thread where the error occurred (usually the TAPI dispatcher thread), never after
        /// <see cref="Shutdown"/> has returned. Exceptions thrown by handlers of this event are ignored.
        /// The exceptions are also written to System.Diagnostics.Trace.
        /// </summary>
        public event EventHandler<TapiErrorEventArgs> UnhandledError;


        /// <summary>
        /// Constructor for the TapiManager
        /// </summary>
        /// <param name="appname">Application Name</param>
        public TapiManager(string appname)
            : this(appname, TapiVersion.V31)
        {
        }

        /// <summary>
        /// Constructor for the TapiManager
        /// </summary>
        /// <param name="appName">Application Name</param>
        /// <param name="ver">TapiVersion</param>
        public TapiManager(string appName, TapiVersion ver)
            : this(appName, ver, true)
        {
		}

        /// <summary>
        /// Constructor for the TapiManager
        /// </summary>
        /// <param name="appName">Application Name</param>
        /// <param name="ver">TapiVersion</param>
        /// <param name="initializePhones">False to skip phoneInitializeEx and all phone devices (Phones stays empty).
        /// Useful when only line devices are needed: a faulty phone driver can then not disturb the line handling.</param>
        public TapiManager(string appName, TapiVersion ver, bool initializePhones)
        {
            _appName = appName;
            _requestedVersion = (int)ver;
            _lineVersion = (int) ver;
            _phoneVersion = (int)ver;
            _initializePhones = initializePhones;
        }

        /// <summary>
        /// True if phone devices are initialized (see constructor parameter initializePhones).
        /// </summary>
        public bool InitializePhones
        {
            get { return _initializePhones; }
        }

        /// <summary>
        /// This method initializes the TAPI infrastructure.
        /// </summary>
        /// <returns>true/false success indicator</returns>
        public bool Initialize()
        {
            lock (_stateLock)
            {
                if (!_hTapiLine.IsInvalid || !_hTapiPhone.IsInvalid)
                    throw new TapiException("TAPI has already been initialized.", NativeMethods.LINEERR_OPERATIONUNAVAIL);

                _evtStop.Reset();
                lock (_dispatchQueue)
                {
                    _dispatchQueue.Clear();
                    _dispatcherStop = false;
                }
                lock (_requestLock)
                {
                    _requests.Clear();
                    _earlyReplies.Clear();
                }
                lock (_providers)
                {
                    _providers.Clear();
                }
                _lineVersion = _requestedVersion;
                _phoneVersion = _requestedVersion;
                _shutdown = false;

                try
                {
                    int numLines = InitializeLineDevices();
                    int numPhones = _initializePhones ? InitializePhoneDevices() : 0;

                    if (numLines > 0 || numPhones > 0)
                    {
                        _workerThread = new Thread(ProcessTapiMessages)
                        {
                            Name = "Tapi Message Processor",
                            IsBackground = true,
                        };
                        _dispatcherThread = new Thread(DispatchTapiMessages)
                        {
                            Name = "Tapi Event Dispatcher",
                            IsBackground = true,
                        };
                        _dispatcherThread.Start();
                        _workerThread.Start();

                        try
                        {
                            ReadProviderList();
                        }
                        catch (Exception ex)
                        {
                            ReportError(ex, "ReadProviderList");
                        }

                        try
                        {
                            _locInfo = new LocationInformation(this);
                        }
                        catch (Exception ex)
                        {
                            ReportError(ex, "LocationInformation");
                        }

                        return true;
                    }

                    // Nothing to work with: release what TAPI gave us so a later Initialize can retry.
                    ShutdownCore();
                    return false;
                }
                catch
                {
                    ShutdownCore();
                    throw;
                }
            }
        }

        private int InitializeLineDevices()
        {
            var parms = new LINEINITIALIZEEXPARAMS();
            parms.dwTotalSize = parms.dwNeededSize = parms.dwUsedSize = Marshal.SizeOf(parms);
            parms.dwOptions = NativeMethods.LINEINITIALIZEEXOPTION_USEEVENT;
            parms.dwCompletionKey = IntPtr.Zero;
            parms.hEvent = IntPtr.Zero;

            int numDevices; uint hTapi;

            int rc = NativeMethods.lineInitializeEx(out hTapi, IntPtr.Zero, null, _appName,
                    out numDevices, ref _lineVersion, ref parms);
            if (rc == NativeMethods.LINEERR_OK)
            {
                _hTapiLine = new HTLINEAPP(hTapi, true);
                _evtReceivedLineEvent.SafeWaitHandle = new SafeWaitHandle(parms.hEvent, false);

                for (int i = 0; i < numDevices; i++)
                {
                    // one faulty device must not break Initialize; skip it.
                    TapiLine line;
                    try
                    {
                        line = new TapiLine(this, i);
                    }
                    catch (Exception ex)
                    {
                        ReportError(new TapiException(string.Format(CultureInfo.InvariantCulture, "Line device {0} skipped", i), NativeMethods.LINEERR_OPERATIONFAILED, ex), "Initialize");
                        continue;
                    }
                    AddLine(line);
                }
            }
            else
            {
                numDevices = 0;
            }
            return numDevices;
        }

        private int InitializePhoneDevices()
        {
            var parms = new PHONEINITIALIZEEXPARAMS();
            parms.dwTotalSize = parms.dwNeededSize = parms.dwUsedSize = Marshal.SizeOf(parms);
            parms.dwOptions = NativeMethods.PHONEINITIALIZEEXOPTION_USEEVENT;
            parms.dwCompletionKey = IntPtr.Zero;
            parms.hEvent = IntPtr.Zero;

            int numDevices; uint hTapi;

            int rc = NativeMethods.phoneInitializeEx(out hTapi, IntPtr.Zero, null, _appName,
                    out numDevices, ref _phoneVersion, ref parms);
            if (rc == NativeMethods.PHONEERR_OK)
            {
                _hTapiPhone = new HTPHONEAPP(hTapi, true);
                _evtReceivedPhoneEvent.SafeWaitHandle = new SafeWaitHandle(parms.hEvent, false);

                for (int i = 0; i < numDevices; i++)
                {
                    // one faulty device must not break Initialize; skip it.
                    TapiPhone phone;
                    try
                    {
                        phone = new TapiPhone(this, i);
                    }
                    catch (Exception ex)
                    {
                        ReportError(new TapiException(string.Format(CultureInfo.InvariantCulture, "Phone device {0} skipped", i), NativeMethods.PHONEERR_OPERATIONFAILED, ex), "Initialize");
                        continue;
                    }
                    AddPhone(phone);
                }
            }
            else
            {
                numDevices = 0;
            }
            return numDevices;
        }

        private void AddLine(TapiLine line)
        {
            line.NewCall += HandleNewCall;
            line.CallStateChanged += HandleCallStateChanged;
            line.CallInfoChanged += HandleCallInfoChanged;
            line.AddressChanged += HandleAddressChanged;
            line.Changed += HandleLineChanged;
            line.Ringing += HandleLineRinging;

            lock (_deviceLock)
            {
                line.CallbackCookie = ++_nextCookie;
                _linesByCookie[line.CallbackCookie] = line;
                _lineArray.Add(line);
            }
        }

        private void AddPhone(TapiPhone phone)
        {
            lock (_deviceLock)
            {
                phone.CallbackCookie = ++_nextCookie;
                _phonesByCookie[phone.CallbackCookie] = phone;
                _phoneArray.Add(phone);
            }
        }

        /// <summary>
        /// This returns the list of <see cref="TapiLine"/> objects which can be worked with.
        /// </summary>
        public TapiLine[] Lines
        {
            get { lock (_deviceLock) { return _lineArray.ToArray(); } }
        }

        /// <summary>
        /// This returns the list of <see cref="TapiPhone"/> objects which can be used.
        /// </summary>
        public TapiPhone[] Phones
        {
            get { lock (_deviceLock) { return _phoneArray.ToArray(); } }
        }

        /// <summary>
        /// This returns a list of <see cref="TapiProvider"/> objects represented installed .TSP drivers.
        /// </summary>
        public TapiProvider[] Providers
        {
            get { lock (_providers) { return _providers.ToArray(); } }
        }

        /// <summary>
        /// This returns the <see cref="LocationInformation"/> object which holds location, calling card and country information.
        /// </summary>
        public LocationInformation LocationInformation
        {
            get { return _locInfo; }
        }

        /// <summary>
        /// This method shuts down the TAPI system and releases all handles.
        /// It may be called more than once, also when <see cref="Initialize"/> failed or was never called.
        /// After it returned no further events are raised.
        /// </summary>
        public void Shutdown()
        {
            lock (_stateLock)
            {
                ShutdownCore();
            }
        }

        private void ShutdownCore()
        {
            _shutdown = true;
            _evtStop.Set();

            // 1. Stop the message retrieval thread.
            Thread worker = _workerThread;
            _workerThread = null;
            if (worker != null && worker != Thread.CurrentThread && !worker.Join(5000))
            {
                worker.Interrupt();
                worker.Join(1000);
            }

            // 2. Stop the dispatcher. An event handler which is blocked (e.g. waiting for the UI thread that is
            //    calling Shutdown right now) must not deadlock Shutdown - hence the bounded Join; it will not
            //    raise any further events because _shutdown is set.
            lock (_dispatchQueue)
            {
                _dispatcherStop = true;
                _dispatchQueue.Clear();
                Monitor.PulseAll(_dispatchQueue);
            }
            Thread dispatcher = _dispatcherThread;
            _dispatcherThread = null;
            if (dispatcher != null && dispatcher != Thread.CurrentThread)
                dispatcher.Join(2000);

            // 3. Close all devices (snapshot, the lists are cleared under the lock).
            TapiLine[] lines;
            TapiPhone[] phones;
            lock (_deviceLock)
            {
                lines = _lineArray.ToArray();
                phones = _phoneArray.ToArray();
                _lineArray.Clear();
                _phoneArray.Clear();
                _linesByCookie.Clear();
                _phonesByCookie.Clear();
            }

            foreach (TapiLine line in lines)
            {
                try
                {
                    line.Close();
                }
                catch (Exception ex)
                {
                    Trace.WriteLine("TAPI line close exception: " + ex.Message);
                }
            }

            foreach (TapiPhone phone in phones)
            {
                try
                {
                    if (phone.IsOpen)
                        phone.Close();
                }
                catch (Exception ex)
                {
                    Trace.WriteLine("TAPI phone close exception: " + ex.Message);
                }
            }

            // 4. Release TAPI.
            try 
            {
                _hTapiLine.Close();
            }
            catch
            {
                _hTapiLine.SetHandleAsInvalid();
            }

            try
            {
                _hTapiPhone.Close();
            }
            catch
            {
                _hTapiPhone.SetHandleAsInvalid();
            }

            // 5. Fail everything still waiting.
            lock (_pendingCallStateMessages)
            {
                _pendingCallStateMessages.Clear();
            }

            PendingTapiRequest[] requests;
            lock (_requestLock)
            {
                requests = _requests.Values.ToArray();
                _requests.Clear();
                _earlyReplies.Clear();
            }
            // Buffers of abandoned (timed out) requests are deliberately not freed here (a few bytes); we cannot
            // prove TAPI will not write into them anymore.
            foreach (PendingTapiRequest req in requests)
                req.CompleteRequest(NativeMethods.LINEERR_OPERATIONFAILED);
        }

        private void ReadProviderList()
        {
            var lpl = new LINEPROVIDERLIST();
            var providers = new List<TapiProvider>();

            int rc, neededSize = 1024;
            do
            {
                lpl.dwTotalSize = neededSize;
                IntPtr pLpl = Marshal.AllocHGlobal(neededSize);
                Marshal.StructureToPtr(lpl, pLpl, true);
                rc = NativeMethods.lineGetProviderList((int)TapiVersion.V21, pLpl);
                Marshal.PtrToStructure(pLpl, lpl);
                if (lpl.dwNeededSize > neededSize)
                {
                    neededSize = lpl.dwNeededSize;
                    rc = NativeMethods.LINEERR_STRUCTURETOOSMALL;
                }
                else if (rc == NativeMethods.LINEERR_OK)
                {
                    var rawBuffer = new byte[lpl.dwUsedSize];
                    Marshal.Copy(pLpl, rawBuffer, 0, lpl.dwUsedSize);
                    for (int i = 0; i < lpl.dwNumProviders; i++)
                        providers.Add(ReadTapiProviderInfo(lpl, rawBuffer, i));
                }
                Marshal.FreeHGlobal(pLpl);
            }
            while (rc == NativeMethods.LINEERR_STRUCTURETOOSMALL);

            lock (_providers)
            {
                _providers.Clear();
                _providers.AddRange(providers);
            }
        }

        private static TapiProvider ReadTapiProviderInfo(LINEPROVIDERLIST lpl, byte[] rawBuffer, int pos)
        {
            var lpe = new LINEPROVIDERENTRY();
            int size = Marshal.SizeOf(lpe);
            pos = lpl.dwProviderListOffset + (pos * size);
            IntPtr pLpe = Marshal.AllocHGlobal(size);
            Marshal.Copy(rawBuffer, pos, pLpe, size);
            Marshal.PtrToStructure(pLpe, lpe);
            Marshal.FreeHGlobal(pLpe);

            return new TapiProvider(lpe.dwPermanentProviderID, 
                NativeMethods.GetString(rawBuffer, 
                lpe.dwProviderFilenameOffset, lpe.dwProviderFilenameSize, 
                NativeMethods.STRINGFORMAT_UNICODE));
        }

        void IDisposable.Dispose()
        {
            Shutdown();
        }

        internal HTLINEAPP LineHandle
        {
            get { return _hTapiLine; }
        }

        internal HTPHONEAPP PhoneHandle
        {
            get { return _hTapiPhone; }
        }

        /// <summary>
        /// This returns a specific line device using the permanent line id.
        /// </summary>
        /// <param name="permanentLineId">Id searching for</param>
        /// <returns>TapiLine</returns>
        public TapiLine GetLineByPermanentId(int permanentLineId)
        {
            lock (_deviceLock)
            {
                return _lineArray.FirstOrDefault(line => line.PermanentId == permanentLineId);
            }
        }

        /// <summary>
        /// Locates a name using the line name as the search criteria
        /// </summary>
        /// <param name="name">Name of the line</param>
        /// <param name="ignoreCase">True/False whether should be case-sensitive search</param>
        /// <returns>TapiLine or null</returns>
        public TapiLine GetLineByName(string name, bool ignoreCase)
        {
            if (!String.IsNullOrEmpty(name))
            {
                lock (_deviceLock)
                {
                    return _lineArray.FirstOrDefault(line => string.Compare(line.Name, name, ignoreCase, CultureInfo.InvariantCulture) == 0);
                }
            }

            // Not found
            return null;
        }

        /// <summary>
        /// This returns a specific line phone using the permanent phone id.
        /// </summary>
        /// <param name="permanentLineId">Id searching for</param>
        /// <returns>TapiPhone</returns>
        public TapiPhone GetPhoneByPermanentId(int permanentLineId)
        {
            lock (_deviceLock)
            {
                return _phoneArray.FirstOrDefault(phone => phone.PermanentId == permanentLineId);
            }
        }

        private TapiLine FindLineByDeviceId(int deviceId)
        {
            lock (_deviceLock)
            {
                return _lineArray.FirstOrDefault(line => line.Id == deviceId);
            }
        }

        private TapiPhone FindPhoneByDeviceId(int deviceId)
        {
            lock (_deviceLock)
            {
                return _phoneArray.FirstOrDefault(phone => phone.Id == deviceId);
            }
        }

        private TapiLine FindLineByCookie(IntPtr callbackInstance)
        {
            int cookie = NativeMethods.ParamToInt(callbackInstance);
            lock (_deviceLock)
            {
                TapiLine line;
                return _linesByCookie.TryGetValue(cookie, out line) ? line : null;
            }
        }

        private TapiPhone FindPhoneByCookie(IntPtr callbackInstance)
        {
            int cookie = NativeMethods.ParamToInt(callbackInstance);
            lock (_deviceLock)
            {
                TapiPhone phone;
                return _phonesByCookie.TryGetValue(cookie, out phone) ? phone : null;
            }
        }

        /// <summary>
        /// Retrieves the TAPI messages (worker thread). Completions are handled here, everything else is queued
        /// for the dispatcher thread.
        /// </summary>
		private void ProcessTapiMessages()
		{
            // Only wait on the TAPI events which belong to a successful initialization.
            var waitList = new List<WaitHandle> { _evtStop };
            int lineIndex = -1, phoneIndex = -1;
            if (!_hTapiLine.IsInvalid)
            {
                lineIndex = waitList.Count;
                waitList.Add(_evtReceivedLineEvent);
            }
            if (!_hTapiPhone.IsInvalid)
            {
                phoneIndex = waitList.Count;
                waitList.Add(_evtReceivedPhoneEvent);
            }
            WaitHandle[] arrWait = waitList.ToArray();

            for (;;)
            {
                // rc/msg per iteration - previously a stale rc re-dispatched the last message.
                int rc = -1;
                var msg = new LINEMESSAGE();
                try
                {
                    int which = WaitHandle.WaitAny(arrWait);
                    if (which == 0 || _shutdown)
                        break;
                    if (which == lineIndex)
                        rc = NativeMethods.lineGetMessage(_hTapiLine, ref msg, 0);
                    else if (which == phoneIndex)
                        rc = NativeMethods.phoneGetMessage(_hTapiPhone, ref msg, 0);
                }
                // Someone called Shutdown with pending requests..
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (ThreadInterruptedException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    // Unexpected (e.g. invalid wait handle): report and stop instead of spinning on the error.
                    ReportError(ex, "GetMessage");
                    break;
                }

                if (rc != NativeMethods.LINEERR_OK)
                {
                    // Queue empty or handle gone; avoid a hot loop if the event stays signalled.
                    if (_evtStop.WaitOne(10))
                        break;
                    continue;
                }

                try
                {
                    RouteMessage(msg);
                }
                catch (Exception ex)
                {
                    ReportError(ex, msg.dwMessageID.ToString());
                }
            }
		}

        private void RouteMessage(LINEMESSAGE msg)
        {
            switch (msg.dwMessageID)
            {
                // Completions only signal waiting requests -> handle immediately, never queue behind user code
                // (a handler may wait for the UI thread while the UI thread waits for this reply).
                case TapiEvent.LINE_REPLY:
                case TapiEvent.PHONE_REPLY:
                    HandleCompletion(NativeMethods.ParamToInt(msg.dwParam1), NativeMethods.ParamToInt(msg.dwParam2));
                    break;

                case TapiEvent.LINE_GATHERDIGITS:
                    {
                        TapiCall call = TapiCall.FindCallByHandle(msg.hDevice);
                        if (call != null)
                            call.OnGatherDigitsComplete(NativeMethods.ParamToInt(msg.dwParam1));
                    }
                    break;

                case TapiEvent.LINE_GENERATE:
                    {
                        TapiCall call = TapiCall.FindCallByHandle(msg.hDevice);
                        if (call != null)
                            call.OnGenerateDigitsOrToneComplete(NativeMethods.ParamToInt(msg.dwParam1));
                    }
                    break;

                default:
                    EnqueueForDispatcher(msg);
                    break;
            }
        }

        private void EnqueueForDispatcher(LINEMESSAGE msg)
        {
            lock (_dispatchQueue)
            {
                if (_dispatcherStop)
                    return;
                _dispatchQueue.Enqueue(msg);
                Monitor.Pulse(_dispatchQueue);
            }
        }

        /// <summary>
        /// Dispatcher thread: processes the queued messages strictly in order and raises the events.
        /// </summary>
        private void DispatchTapiMessages()
        {
            for (;;)
            {
                LINEMESSAGE msg = new LINEMESSAGE();
                bool haveMessage = false;
                lock (_dispatchQueue)
                {
                    if (_dispatchQueue.Count == 0 && !_dispatcherStop)
                        Monitor.Wait(_dispatchQueue, 1000); // timeout -> housekeeping below
                    if (_dispatcherStop)
                        return;
                    if (_dispatchQueue.Count > 0)
                    {
                        msg = _dispatchQueue.Dequeue();
                        haveMessage = true;
                    }
                }

                if (_shutdown)
                    return;

                if (haveMessage)
                {
                    try
                    {
                        ProcessTapiMessage(msg);
                    }
                    catch (Exception ex)
                    {
                        ReportError(ex, msg.dwMessageID.ToString());
                    }
                }

                // replay/expire queued LINE_CALLSTATEs regularly, not only when a call object is created.
                try
                {
                    ReportQueuedCallStateChanges();
                }
                catch (Exception ex)
                {
                    ReportError(ex, "LINE_CALLSTATE (queued)");
                }
            }
        }

        private void ProcessTapiMessage(LINEMESSAGE msg)
        {
            switch (msg.dwMessageID)
            {
                case DrainPendingCallStatesMarker:
                    // Handled by ReportQueuedCallStateChanges after each message.
                    break;

                case TapiEvent.LINE_CALLSTATE:
                    {
                        TapiCall call = TapiCall.FindCallByHandle(msg.hDevice);
                        if (call != null)
                        {
                            // Older queued states of this call first, so the order is preserved.
                            ReportQueuedCallStateChanges();
                            call.OnCallStateChange(NativeMethods.ParamToInt(msg.dwParam1), msg.dwParam2, (MediaModes)NativeMethods.ParamToInt(msg.dwParam3));
                        }
                        else
                        {
                            // Call doesn't exist (yet), wait for a LINE_REPLY to add the call.
                            lock (_pendingCallStateMessages)
                            {
                                if (_pendingCallStateMessages.Count >= MaxPendingCallStateMessages)
                                    _pendingCallStateMessages.RemoveAt(0);
                                _pendingCallStateMessages.Add(Tuple.Create(DateTime.UtcNow, msg));
                            }
                        }
                    }
                    break;
                case TapiEvent.LINE_CALLINFO:
                    {
                        TapiCall call = TapiCall.FindCallByHandle(msg.hDevice);
                        if (call != null)
                            call.OnCallInfoChange(NativeMethods.ParamToInt(msg.dwParam1));
                    }
                    break;

                case TapiEvent.LINE_GATHERDIGITS:
                    {
                        TapiCall call = TapiCall.FindCallByHandle(msg.hDevice);
                        if (call != null)
                            call.OnGatherDigitsComplete(NativeMethods.ParamToInt(msg.dwParam1));
                    }
                    break;

                case TapiEvent.LINE_GENERATE:
                    {
                        TapiCall call = TapiCall.FindCallByHandle(msg.hDevice);
                        if (call != null)
                            call.OnGenerateDigitsOrToneComplete(NativeMethods.ParamToInt(msg.dwParam1));
                    }
                    break;

                case TapiEvent.LINE_MONITORDIGITS:
                    {
                        TapiCall call = TapiCall.FindCallByHandle(msg.hDevice);
                        if (call != null)
                            call.OnDigitDetected(NativeMethods.ParamToInt(msg.dwParam1), NativeMethods.ParamToInt(msg.dwParam2));
                    }
                    break;

                case TapiEvent.LINE_MONITORMEDIA:
                    {
                        TapiCall call = TapiCall.FindCallByHandle(msg.hDevice);
                        if (call != null)
                            call.OnMediaModeDetected((MediaModes)NativeMethods.ParamToInt(msg.dwParam1));
                    }
                    break;

                case TapiEvent.LINE_MONITORTONE:
                    {
                        TapiCall call = TapiCall.FindCallByHandle(msg.hDevice);
                        if (call != null)
                            call.OnToneDetected(NativeMethods.ParamToInt(msg.dwParam1));
                    }
                    break;

                case TapiEvent.LINE_LINEDEVSTATE:
                    if (NativeMethods.ParamToInt(msg.dwParam1) == NativeMethods.LINEDEVSTATE_REINIT && NativeMethods.ParamToInt(msg.dwParam2) == 0)
                    {
                        RaiseEvent(ReinitRequired, this, "ReinitRequired");
                    }
                    goto case TapiEvent.LINE_CLOSE;

                case TapiEvent.LINE_DEVSPECIFIC:
                    {
                        // hDevice is either the line or a call on that line.
                        TapiLine line = FindLineByCookie(msg.dwCallbackInstance);
                        TapiCall call = TapiCall.FindCallByHandle(msg.hDevice);
                        if (call != null && (line == null || call.Line == line))
                            ((TapiLine)call.Line).OnDeviceSpecific(call, msg.dwParam1, msg.dwParam2, msg.dwParam3);
                        else
                            goto case TapiEvent.LINE_CLOSE;
                    }
                    break;

                case TapiEvent.LINE_DEVSPECIFICFEATURE:
                    {
                        TapiLine line = FindLineByCookie(msg.dwCallbackInstance);
                        if (line != null)
                            line.OnDeviceSpecific(null, msg.dwParam1, msg.dwParam2, msg.dwParam3);
                    }
                    break;

                case TapiEvent.LINE_AGENTSTATUS:
                case TapiEvent.LINE_AGENTSTATUSEX:
                case TapiEvent.LINE_AGENTSPECIFIC:
                case TapiEvent.LINE_AGENTSESSIONSTATUS:
                case TapiEvent.LINE_PROXYREQUEST:
                case TapiEvent.LINE_PROXYSTATUS:
                case TapiEvent.LINE_QUEUESTATUS:
                case TapiEvent.LINE_REQUEST:
                    break;

                // these belong to the phone (previously they fell through into HandleCompletion).
                case TapiEvent.PHONE_BUTTON:
                case TapiEvent.PHONE_CLOSE:
                case TapiEvent.PHONE_DEVSPECIFIC:
                case TapiEvent.PHONE_STATE:
                    {
                        TapiPhone phone = FindPhoneByCookie(msg.dwCallbackInstance);
                        if (phone != null)
                            phone.OnPhoneMessage(msg.dwMessageID, msg.dwParam1, msg.dwParam2, msg.dwParam3);
                    }
                    break;

                case TapiEvent.PHONE_REPLY:
                case TapiEvent.LINE_REPLY:
                    HandleCompletion(NativeMethods.ParamToInt(msg.dwParam1), NativeMethods.ParamToInt(msg.dwParam2));
                    break;

                case TapiEvent.PHONE_CREATE:
                    {
                        int deviceId = NativeMethods.ParamToInt(msg.dwParam1);
                        if (_hTapiPhone.IsInvalid || FindPhoneByDeviceId(deviceId) != null)
                            break;
                        var newPhone = new TapiPhone(this, deviceId);
                        AddPhone(newPhone);
                        RaiseEvent(PhoneAdded, this, new PhoneAddedEventArgs(newPhone), "PhoneAdded");
                    }
                    break;

                case TapiEvent.PHONE_REMOVE:
                    {
                        // dwParam1 is the device id, not an index into our list (skipped devices).
                        TapiPhone phone = FindPhoneByDeviceId(NativeMethods.ParamToInt(msg.dwParam1));
                        if (phone != null)
                        {
                            phone.IsValid = false;
                            RaiseEvent(PhoneRemoved, this, new PhoneRemovedEventArgs(phone), "PhoneRemoved");
                        }
                    }
                    break;

                case TapiEvent.LINE_ADDRESSSTATE:
                case TapiEvent.LINE_CLOSE:
                case TapiEvent.LINE_APPNEWCALL:
                    {
                        // dwCallbackInstance is our cookie (lineOpen) - no call through a function pointer
                        // into a possibly collected delegate any more. Unknown cookie -> ignore.
                        TapiLine line = FindLineByCookie(msg.dwCallbackInstance);
                        if (line != null)
                            line.OnLineMessage(msg.dwMessageID, msg.dwParam1, msg.dwParam2, msg.dwParam3);
                    }
                    break;

                case TapiEvent.LINE_CREATE:
                    {
                        int deviceId = NativeMethods.ParamToInt(msg.dwParam1);
                        if (FindLineByDeviceId(deviceId) != null)
                            break;
                        var newLine = new TapiLine(this, deviceId);
                        AddLine(newLine);
                        RaiseEvent(LineAdded, this, new LineAddedEventArgs(newLine), "LineAdded");
                    }
                    break;

                case TapiEvent.LINE_REMOVE:
                    {
                        // dwParam1 is the device id, not an index into our list (skipped devices).
                        TapiLine line = FindLineByDeviceId(NativeMethods.ParamToInt(msg.dwParam1));
                        if (line != null)
                        {
                            line.IsValid = false;
                            RaiseEvent(LineRemoved, this, new LineRemovedEventArgs(line), "LineRemoved");
                        }
                    }
                    break;
                
                default:
                    break;
            }
        }

        /// <summary>
        /// Completes a pending request. A reply that arrives before the request was registered
        /// (AddAsyncRequest) is remembered and picked up by the registration (previously a 5 s busy wait,
        /// after which the reply was dropped and the caller hung forever).
        /// </summary>
        internal void HandleCompletion(int reqId, long finalResult)
        {
            PendingTapiRequest req;
            lock (_requestLock)
            {
                if (_requests.TryGetValue(reqId, out req))
                {
                    _requests.Remove(reqId);
                }
                else
                {
                    PurgeEarlyReplies();
                    _earlyReplies[reqId] = Tuple.Create(DateTime.UtcNow, finalResult);
                    return;
                }
            }
            CompleteRequest(req, finalResult);
        }

        internal void HandleCompletion(int reqId, IntPtr finalResult)
        {
            HandleCompletion(reqId, NativeMethods.ParamToInt(finalResult));
        }

        private void PurgeEarlyReplies()
        {
            if (_earlyReplies.Count == 0)
                return;
            DateTime limit = DateTime.UtcNow.AddSeconds(-EarlyReplyLifetimeSeconds);
            foreach (int key in _earlyReplies.Where(kv => kv.Value.Item1 < limit).Select(kv => kv.Key).ToList())
                _earlyReplies.Remove(key);
        }

        private void CompleteRequest(PendingTapiRequest req, long finalResult)
        {
            bool wasAbandoned;
            if (req.CompleteRequest(finalResult, out wasAbandoned) && wasAbandoned)
                ReleaseAbandonedRequest(req, finalResult);
        }

        /// <summary>
        /// The synchronous caller gave up (timeout). TAPI has now written the output buffer; free it and
        /// release call handles which nobody will ever own.
        /// </summary>
        private void ReleaseAbandonedRequest(PendingTapiRequest req, long finalResult)
        {
            if (req.ApiData == IntPtr.Zero)
                return;
            try
            {
                if (finalResult == 0)
                {
                    for (int i = 0; i < req.OutputHandleCount; i++)
                    {
                        uint hCall = unchecked((uint)Marshal.ReadInt32(req.ApiData, i * 4));
                        if (hCall != 0)
                            NativeMethods.lineDeallocateCall(hCall);
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(req.ApiData);
            }
            ReportError(new TapiException(string.Format(CultureInfo.InvariantCulture,
                "Late reply for request {0} (result 0x{1:X}) after the caller timed out", req.AsyncRequestId, finalResult),
                NativeMethods.LINEERR_OPERATIONFAILED), "LINE_REPLY");
        }

		private void HandleNewCall(object sender, NewCallEventArgs e)
		{
            RaiseEvent(NewCall, this, e, "NewCall");
		}

        private void HandleCallStateChanged(object sender, CallStateEventArgs e)
        {
            RaiseEvent(CallStateChanged, this, e, "CallStateChanged");
        }

        private void HandleCallInfoChanged(object sender, CallInfoChangeEventArgs e)
        {
            RaiseEvent(CallInfoChanged, this, e, "CallInfoChanged");
        }

        private void HandleAddressChanged(object sender, AddressInfoChangeEventArgs e)
        {
            RaiseEvent(AddressChanged, this, e, "AddressChanged");
        }

        private void HandleLineChanged(object sender, LineInfoChangeEventArgs e)
        {
            RaiseEvent(LineChanged, this, e, "LineChanged");
        }

        private void HandleLineRinging(object sender, RingEventArgs e)
        {
            RaiseEvent(LineRinging, this, e, "LineRinging");
        }

        /// <summary>
        /// Calls every handler synchronously, each in its own try/catch; stops after Shutdown.
        /// </summary>
        internal void RaiseEvent<T>(EventHandler<T> handler, object sender, T e, string context) where T : EventArgs
        {
            if (handler == null)
                return;
            foreach (EventHandler<T> h in handler.GetInvocationList())
            {
                if (_shutdown)
                    return;
                try
                {
                    h(sender, e);
                }
                catch (Exception ex)
                {
                    ReportError(ex, context);
                }
            }
        }

        private void RaiseEvent(EventHandler handler, object sender, string context)
        {
            if (handler == null)
                return;
            foreach (EventHandler h in handler.GetInvocationList())
            {
                if (_shutdown)
                    return;
                try
                {
                    h(sender, EventArgs.Empty);
                }
                catch (Exception ex)
                {
                    ReportError(ex, context);
                }
            }
        }

        /// <summary>
        /// Reports a caught exception through Trace and <see cref="UnhandledError"/>.
        /// </summary>
        internal void ReportError(Exception ex, string context)
        {
            if (ex == null)
                return;
            Trace.WriteLine(string.Format(CultureInfo.InvariantCulture, "TAPI exception ({0}): {1}", context, ex));
            if (_shutdown || UnhandledError == null)
                return;

            var e = new TapiErrorEventArgs(ex, context);
            if (Thread.CurrentThread == _workerThread)
            {
                // Never run application code on the message thread (it must stay free for LINE_REPLY).
                ThreadPool.QueueUserWorkItem(_ => RaiseUnhandledError(e));
            }
            else
            {
                RaiseUnhandledError(e);
            }
        }

        private void RaiseUnhandledError(TapiErrorEventArgs e)
        {
            EventHandler<TapiErrorEventArgs> handler = UnhandledError;
            if (handler == null || _shutdown)
                return;
            foreach (EventHandler<TapiErrorEventArgs> h in handler.GetInvocationList())
            {
                try
                {
                    h(this, e);
                }
                catch (Exception inner)
                {
                    Trace.WriteLine("TAPI UnhandledError handler exception: " + inner.Message);
                }
            }
        }

        internal IAsyncResult AddAsyncRequest(PendingTapiRequest req)
        {
            if (req.AsyncRequestId != 0)
            {
                req.Owner = this;
                bool failNow = false, completeNow = false;
                long earlyResult = 0;
                PendingTapiRequest replaced = null;
                lock (_requestLock)
                {
                    Tuple<DateTime, long> early;
                    if (_shutdown)
                    {
                        failNow = true;
                    }
                    else if (_earlyReplies.TryGetValue(req.AsyncRequestId, out early))
                    {
                        _earlyReplies.Remove(req.AsyncRequestId);
                        completeNow = true;
                        earlyResult = early.Item2;
                    }
                    else
                    {
                        _requests.TryGetValue(req.AsyncRequestId, out replaced);
                        _requests[req.AsyncRequestId] = req;
                    }
                }

                if (replaced != null && replaced != req)
                    CompleteRequest(replaced, NativeMethods.LINEERR_OPERATIONFAILED);
                if (failNow)
                    req.CompleteRequest(NativeMethods.LINEERR_OPERATIONFAILED);
                else if (completeNow)
                    CompleteRequest(req, earlyResult);
            }
            return req;
        }

        /// <summary>
        /// Waits (bounded) for the reply of an asynchronous TAPI function used by a synchronous wrapper.
        /// </summary>
        /// <param name="rc">Return value of the TAPI function (request id &gt; 0, 0 = done, &lt; 0 = error)</param>
        /// <param name="apiName">Name for the exception text</param>
        /// <returns>Final result (0 = success, &lt; 0 = LINEERR_/PHONEERR_)</returns>
        internal long WaitForAsyncReply(int rc, string apiName)
        {
            if (rc <= 0)
                return rc;

            var req = new PendingTapiRequest(rc, null, null);
            AddAsyncRequest(req);
            if (!req.Wait(SyncRequestTimeoutMilliseconds) && req.TryAbandon())
                throw new TapiException(apiName + ": no reply from TAPI within " + (SyncRequestTimeoutMilliseconds / 1000) + " s", NativeMethods.LINEERR_OPERATIONFAILED);
            req.Dispose();
            return req.Result;
        }

        /// <summary>
        /// Calls an asynchronous TAPI function which returns call handles (lphCall etc.). TAPI writes those
        /// handles asynchronously when the LINE_REPLY arrives, so they must not live on the managed stack: the
        /// buffer is unmanaged and stays alive until the reply arrived. On timeout it is handed over to the
        /// pending request and released when the late reply comes in.
        /// </summary>
        /// <param name="handleCount">Number of 4-byte HCALL slots; the API delegate receives the base pointer.</param>
        /// <param name="apiName">Name for the exception text</param>
        /// <param name="api">Invokes the TAPI function with the buffer and returns its return value</param>
        /// <returns>The handles (0 = not returned)</returns>
        internal uint[] InvokeAsyncWithHandles(int handleCount, string apiName, Func<IntPtr, int> api)
        {
            IntPtr buffer = Marshal.AllocHGlobal(4 * handleCount);
            for (int i = 0; i < handleCount; i++)
                Marshal.WriteInt32(buffer, i * 4, 0);

            int rc;
            try
            {
                rc = api(buffer);
            }
            catch
            {
                // P/Invoke did not reach TAPI (e.g. closed handle) -> nobody writes into the buffer.
                Marshal.FreeHGlobal(buffer);
                throw;
            }

            if (rc < 0)
            {
                Marshal.FreeHGlobal(buffer);
                throw new TapiException(apiName + " failed", rc);
            }

            if (rc > 0)
            {
                var req = new PendingTapiRequest(rc, null, null, buffer, 4 * handleCount) { OutputHandleCount = handleCount };
                AddAsyncRequest(req);
                if (!req.Wait(SyncRequestTimeoutMilliseconds) && req.TryAbandon())
                {
                    // Buffer now belongs to the request (released by ReleaseAbandonedRequest).
                    throw new TapiException(apiName + ": no reply from TAPI within " + (SyncRequestTimeoutMilliseconds / 1000) + " s", NativeMethods.LINEERR_OPERATIONFAILED);
                }
                req.Dispose();
                if (req.Result < 0)
                {
                    Marshal.FreeHGlobal(buffer);
                    throw new TapiException(apiName + " failed", req.Result);
                }
            }

            var handles = new uint[handleCount];
            for (int i = 0; i < handleCount; i++)
                handles[i] = unchecked((uint)Marshal.ReadInt32(buffer, i * 4));
            Marshal.FreeHGlobal(buffer);
            return handles;
        }

        internal int GetAsyncRequestid()
        {
            int id = Interlocked.Decrement(ref _nextId);
            if (id >= 0)
            {
                _nextId = -1;
                return GetAsyncRequestid();
            }
            return id;
        }

        /// <summary>
        /// A call object was created outside the dispatcher (e.g. MakeCall). Let the dispatcher replay
        /// LINE_CALLSTATE messages which arrived before the object existed - on its own thread, in order.
        /// </summary>
        internal void NotifyCallCreated()
        {
            // No look at _pendingCallStateMessages here: the caller may hold the CallsMap lock, the dispatcher
            // takes them in the opposite order.
            EnqueueForDispatcher(new LINEMESSAGE { dwMessageID = DrainPendingCallStatesMarker });
        }

        /// <summary>
        /// This is used to report LINE_CALLSTATE changes which got queued up due
        /// to an async request creating calls. Runs on the dispatcher thread only.
        /// </summary>
	    internal void ReportQueuedCallStateChanges()
	    {
            List<Tuple<DateTime, LINEMESSAGE>> ready = null;
            lock (_pendingCallStateMessages)
            {
                if (_pendingCallStateMessages.Count == 0)
                    return;

                DateTime limit = DateTime.UtcNow.AddSeconds(-PendingCallStateLifetimeSeconds);
                for (int i = 0; i < _pendingCallStateMessages.Count; i++)
                {
                    bool remove = false;
                    var entry = _pendingCallStateMessages[i];
                    if (TapiCall.FindCallByHandle(entry.Item2.hDevice) != null)
                    {
                        if (ready == null)
                            ready = new List<Tuple<DateTime, LINEMESSAGE>>();
                        ready.Add(entry);
                        remove = true;
                    }
                    // Not found - has it been queued up too long?
                    else if (entry.Item1 < limit)
                    {
                        remove = true;
                    }

                    // Remove this item if it was processed, or timed out.
                    if (remove)
                    {
                        _pendingCallStateMessages.RemoveAt(i);
                        i--;
                    }
                }
            }

            // Raise outside the lock (user code), in the original order.
            if (ready != null)
            {
                foreach (var entry in ready)
                {
                    LINEMESSAGE msg = entry.Item2;
                    TapiCall call = TapiCall.FindCallByHandle(msg.hDevice);
                    if (call != null)
                        call.OnCallStateChange(NativeMethods.ParamToInt(msg.dwParam1), msg.dwParam2, (MediaModes)NativeMethods.ParamToInt(msg.dwParam3));
                }
            }
	    }
    }
}
