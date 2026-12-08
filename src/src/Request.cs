// Request.cs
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
// Modified by paro IT GmbH, 2026: completion exactly once and thread-safe, bounded waits, WaitHandle created on demand, no Delegate.BeginInvoke

using System;
using System.Threading;
using System.Diagnostics;

namespace JulMar.Atapi
{
    /// <summary>
    /// This class implements the AsyncRequest support through IAsyncResult
    /// </summary>
    /// <remarks>
    /// Waiting is done on a Monitor internally; the ManualResetEvent for IAsyncResult.AsyncWaitHandle is only
    /// created when somebody asks for it (previously one event per request, never released). CompleteRequest
    /// takes effect once. A request whose synchronous caller gave up after a timeout is marked "abandoned";
    /// TapiManager then frees the unmanaged output buffer (ApiData) when the late reply comes in.
    /// </remarks>
    internal class PendingTapiRequest : IAsyncResult, IDisposable
    {
        private readonly Stopwatch _timeStarted = new Stopwatch();
        private readonly AsyncCallback _callback;
        private readonly object _sync = new object();
        private ManualResetEvent _asyncWaitHandle;
        private bool _completed;
        private bool _abandoned;

        internal PendingTapiRequest(int reqId, AsyncCallback acb, object state)
            : this(reqId, acb, state, IntPtr.Zero, 0)
        {
        }

        internal PendingTapiRequest(int reqId, AsyncCallback acb, object state, IntPtr apiData, int size)
        {
            AsyncRequestId = reqId;
            _timeStarted.Start();
            _callback = acb;
            AsyncState = state;
            ApiData = apiData;
            ApiDataSize = size;

            if (reqId == 0)
            {
                _timeStarted.Stop();
                _completed = true;
            }
        }

        internal int AsyncRequestId { get; private set; }
        internal IntPtr ApiData { get; private set; }
        internal int ApiDataSize { get; private set; }

        /// <summary>
        /// Number of HCALL output slots (4 bytes each) in ApiData. If a successful reply only arrives after
        /// the timeout, these call handles are deallocated so they do not leak.
        /// </summary>
        internal int OutputHandleCount { get; set; }

        /// <summary>
        /// Owner, used to report exceptions thrown by the AsyncCallback through TapiManager.UnhandledError.
        /// </summary>
        internal TapiManager Owner { get; set; }

        /// <summary>
        /// Result code from request
        /// </summary>
        public long Result { get; private set; }

        /// <summary>
        /// Completes the request.  Only the first call has an effect.
        /// </summary>
        /// <param name="resultCode">Final result</param>
        /// <param name="wasAbandoned">True if the synchronous waiter gave up (timeout) before this completion.</param>
        /// <returns>True if this call completed the request.</returns>
        internal bool CompleteRequest(long resultCode, out bool wasAbandoned)
        {
            lock (_sync)
            {
                wasAbandoned = _abandoned;
                if (_completed)
                    return false;
                Result = resultCode;
                _completed = true;
                _timeStarted.Stop();
                if (_asyncWaitHandle != null)
                    _asyncWaitHandle.Set();
                Monitor.PulseAll(_sync);
            }

            if (_callback != null)
            {
                // through the ThreadPool instead of Delegate.BeginInvoke (not supported on .NET Core, upstream #34).
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try
                    {
                        _callback(this);
                    }
                    catch (Exception ex)
                    {
                        Trace.WriteLine("TAPI AsyncCallback exception: " + ex);
                        TapiManager owner = Owner;
                        if (owner != null)
                            owner.ReportError(ex, "AsyncCallback");
                    }
                });
            }
            return true;
        }

        internal void CompleteRequest(long resultCode)
        {
            bool wasAbandoned;
            CompleteRequest(resultCode, out wasAbandoned);
        }

        /// <summary>
        /// Waits for completion.
        /// </summary>
        /// <param name="millisecondsTimeout">Timeout or Timeout.Infinite</param>
        /// <returns>true if completed</returns>
        internal bool Wait(int millisecondsTimeout)
        {
            lock (_sync)
            {
                if (millisecondsTimeout == Timeout.Infinite)
                {
                    while (!_completed)
                        Monitor.Wait(_sync);
                    return true;
                }

                var sw = Stopwatch.StartNew();
                while (!_completed)
                {
                    long remaining = millisecondsTimeout - sw.ElapsedMilliseconds;
                    if (remaining <= 0)
                        return false;
                    Monitor.Wait(_sync, (int)remaining);
                }
                return true;
            }
        }

        /// <summary>
        /// Marks the request as given up by the synchronous waiter.
        /// </summary>
        /// <returns>false if the request completed in the meantime (then it must be handled normally)</returns>
        internal bool TryAbandon()
        {
            lock (_sync)
            {
                if (_completed)
                    return false;
                _abandoned = true;
                return true;
            }
        }

        /// <summary>
        /// Waits for an IAsyncResult returned by this library without needing a kernel wait handle.
        /// </summary>
        internal static void WaitForCompletion(IAsyncResult ar)
        {
            var req = ar as PendingTapiRequest;
            if (req != null)
                req.Wait(Timeout.Infinite);
            else
                ar.AsyncWaitHandle.WaitOne();
        }

        /// <summary>
        /// Releases the wait handle (if one was ever created).
        /// </summary>
        public void Dispose()
        {
            lock (_sync)
            {
                if (_asyncWaitHandle != null)
                {
                    _asyncWaitHandle.Close();
                    _asyncWaitHandle = null;
                }
            }
        }

        /// <summary>
        /// Total elapsed time for the request
        /// </summary>
        public TimeSpan Elapsed
        {
            get { return _timeStarted.Elapsed; }
        }

        /// <summary>
        /// Total elapsed time in milliseconds for the request
        /// </summary>
        public long ElapsedMilliseconds
        {
            get { return _timeStarted.ElapsedMilliseconds; }
        }

        /// <summary>
        /// Async state object
        /// </summary>
        public object AsyncState { get; private set; }

        /// <summary>
        /// Async Wait Handle
        /// </summary>
        public WaitHandle AsyncWaitHandle
        {
            get
            {
                lock (_sync)
                {
                    if (_asyncWaitHandle == null)
                        _asyncWaitHandle = new ManualResetEvent(_completed);
                    return _asyncWaitHandle;
                }
            }
        }

        bool IAsyncResult.CompletedSynchronously
        {
            get { return (AsyncRequestId == 0); }
        }

        bool IAsyncResult.IsCompleted
        {
            get { lock (_sync) { return _completed; } }
        }
    }
}
