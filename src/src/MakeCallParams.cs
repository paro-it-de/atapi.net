// MakeCallParams.cs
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
// Modified by paro IT GmbH, 2026: LINECALLPARAMS with inline (Unicode) data instead of a pointer to freed memory

using System;
using System.Text;
using System.Runtime.InteropServices;
using JulMar.Atapi.Interop;

namespace JulMar.Atapi
{
    /// <summary>
    /// This class holds optional data for MakeCall to use to place a call
    /// </summary>
    public class MakeCallParams
    {
        /// <summary>
        /// Value that specifies the bearer mode for the call. 
        /// </summary>
        public BearerModes BearerMode = BearerModes.Voice;
        /// <summary>
        /// Value that specifies the data rate range requested for the call's data stream in bps (bits per second).
        /// </summary>
        public int MinRate;
        /// <summary>
        /// Value that specifies the data rate range requested for the call's data stream in bps (bits per second).
        /// </summary>
        public int MaxRate;
        /// <summary>
        /// Requested media mode for the call.
        /// </summary>
        public MediaModes MediaMode = MediaModes.InteractiveVoice;
        /// <summary>
        /// Origination address
        /// </summary>
        public string OriginationAddress = string.Empty;
        /// <summary>
        /// Target address (used for SetupConference, SetupTransfer and PrepareAddToConference)
        /// </summary>
        public string TargetAddress = string.Empty;
        /// <summary>
        /// UserUser data to be passed along the call.
        /// </summary>
        public byte[] UserUserInfo;
        /// <summary>
        /// Number of seconds, after the completion of dialing, that the call should wait in the PROCEEDING or RINGBACK state, 
        /// before abandoned by the service provider with a LINECALLSTATE_DISCONNECTED and LINEDISCONNECTMODE_NOANSWER. A value of zero indicates 
        /// that the application does not desire automatic call abandonment. 
        /// </summary>
        public int NoAnswerTimeout;
        /// <summary>
        /// Duration of a comma in the dialable address, in milliseconds. 
        /// </summary>
        public int DialPause;
        /// <summary>
        /// Interdigit time period between successive digits, in milliseconds.
        /// </summary>
        public int DialSpeed;
        /// <summary>
        /// Duration of a digit, in milliseconds. 
        /// </summary>
        public int DigitDuration;
        /// <summary>
        /// Maximum amount of time to wait for a dial tone when a 'W' is used in the dialable address, in milliseconds. 
        /// </summary>
        public int WaitForDialtoneDuration;

        /// <summary>
        /// The originator identity should be concealed (block caller ID).
        /// </summary>
        public bool BlockCallerId;
        /// <summary>
        /// The called party's phone should be automatically taken offhook.
        /// </summary>
        public bool TakeDestinationOffhook;
        /// <summary>
        /// The caller party's phone should be automatically taken offhook.
        /// </summary>
        public bool TakeOriginationOffhook;
        /// <summary>
        /// This flag is used only when placing a call on an address with predictive dialing capability 
        /// (LINEADDRCAPFLAGS_PREDICTIVEDIALER is on in the dwAddrCapFlags member in LINEADDRESSCAPS). 
        /// The flag must be on to enable the enhanced call progress and/or media device monitoring capabilities 
        /// of the device. If this bit is not on, the call will be placed without enhanced call progress or 
        /// media type monitoring, and no automatic transfer will be initiated based on call state. 
        /// </summary>
        public bool WantPredictiveDialing;
        /// <summary>
        /// The call should be originated on an idle call appearance and not join a call in progress. 
        /// When using the lineMakeCall function, if the IDLE value is not set and there is an existing call 
        /// on the line, the function breaks into the existing call if necessary to make the new call. 
        /// If there is no existing call, the function makes the new call as specified
        /// </summary>
        public bool OriginateOnIdleCall = true;
        /// <summary>
        /// The call should be set up as secure. 
        /// </summary>
        public bool WantSecureCall;

        /// <summary>
        /// Constructor
        /// </summary>
        public MakeCallParams()
        {
            MaxRate = 0;
            MinRate = 0;
        }

        static internal IntPtr ProcessCallParams(int addressId, MakeCallParams param, int callFlags)
        {
            IntPtr lpCp = IntPtr.Zero;

            if (param != null)
            {
                var lcp = new LINECALLPARAMS
                  {
                      dwBearerMode = (int) param.BearerMode,
                      dwMinRate = param.MinRate,
                      dwMaxRate = param.MaxRate,
                      dwMediaMode = (int) param.MediaMode,
                      dwCallParamFlags = callFlags
                  };

                if (param.BlockCallerId)
                    lcp.dwCallParamFlags |= NativeMethods.LINECALLPARAMFLAGS_BLOCKID;
                if (param.TakeDestinationOffhook)
                    lcp.dwCallParamFlags |= NativeMethods.LINECALLPARAMFLAGS_DESTOFFHOOK;
                if (param.TakeOriginationOffhook)
                    lcp.dwCallParamFlags |= NativeMethods.LINECALLPARAMFLAGS_ORIGOFFHOOK;
                if (param.OriginateOnIdleCall)
                    lcp.dwCallParamFlags |= NativeMethods.LINECALLPARAMFLAGS_IDLE;
                if (param.WantSecureCall)
                    lcp.dwCallParamFlags |= NativeMethods.LINECALLPARAMFLAGS_SECURE;
                if (param.WantPredictiveDialing)
                    lcp.dwCallParamFlags |= NativeMethods.LINECALLPARAMFLAGS_PREDICTIVEDIAL;

                // variable parts INLINE behind the fixed structure (dwXxxOffset relative to the start of
                // LINECALLPARAMS, dwXxxSize in bytes, dwTotalSize covers everything). Previously a pointer to a
                // separately allocated - and immediately freed - buffer was written at the offset (use-after-free),
                // and the strings were ANSI although the W functions (lineMakeCallW, ...) expect Unicode.
                byte[] uui = (param.UserUserInfo != null && param.UserUserInfo.Length > 0) ? param.UserUserInfo : null;
                byte[] origAddress = String.IsNullOrEmpty(param.OriginationAddress) ? null : Encoding.Unicode.GetBytes(param.OriginationAddress + "\0");
                byte[] targetAddress = String.IsNullOrEmpty(param.TargetAddress) ? null : Encoding.Unicode.GetBytes(param.TargetAddress + "\0");

                lcp.dwNoAnswerTimeout = param.NoAnswerTimeout;
                lcp.dwAddressMode = NativeMethods.LINEADDRESSMODE_ADDRESSID;
                lcp.dwAddressID = addressId;
                lcp.DialParams.dwDialPause = param.DialPause;
                lcp.DialParams.dwDialSpeed = param.DialSpeed;
                lcp.DialParams.dwDigitDuration = param.DigitDuration;
                lcp.DialParams.dwWaitForDialtone = param.WaitForDialtoneDuration;

                int pos = Marshal.SizeOf(lcp);
                if (uui != null)
                {
                    lcp.dwUserUserInfoOffset = pos;
                    lcp.dwUserUserInfoSize = uui.Length;
                    pos = Align4(pos + uui.Length);
                }
                if (origAddress != null)
                {
                    lcp.dwOrigAddressOffset = pos;
                    lcp.dwOrigAddressSize = origAddress.Length;
                    pos = Align4(pos + origAddress.Length);
                }
                if (targetAddress != null)
                {
                    lcp.dwTargetAddressOffset = pos;
                    lcp.dwTargetAddressSize = targetAddress.Length;
                    pos = Align4(pos + targetAddress.Length);
                }
                lcp.dwTotalSize = pos;

                lpCp = Marshal.AllocHGlobal(lcp.dwTotalSize);
                Marshal.Copy(new byte[lcp.dwTotalSize], 0, lpCp, lcp.dwTotalSize);
                Marshal.StructureToPtr(lcp, lpCp, false);
                if (uui != null)
                    Marshal.Copy(uui, 0, lpCp + lcp.dwUserUserInfoOffset, uui.Length);
                if (origAddress != null)
                    Marshal.Copy(origAddress, 0, lpCp + lcp.dwOrigAddressOffset, origAddress.Length);
                if (targetAddress != null)
                    Marshal.Copy(targetAddress, 0, lpCp + lcp.dwTargetAddressOffset, targetAddress.Length);
            }

            return lpCp;
        }

        private static int Align4(int value)
        {
            return (value + 3) & ~3;
        }
    }
}
