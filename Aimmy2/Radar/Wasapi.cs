using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace Whales2.Radar
{
    /// <summary>
    /// The few Windows Core Audio (WASAPI) calls the radar needs: list the audio endpoints, and record one in shared mode,
    /// a playback device through loopback (what's being played) or a recording device. No audio library: COM interop
    /// against mmdeviceapi.h / audioclient.h, all of it on the recording thread except the listing.
    /// </summary>
    internal static class Wasapi
    {
        #region COM

        internal enum DataFlow { Render = 0, Capture = 1 }
        private enum Role { Console = 0, Multimedia = 1 }
        private const uint DeviceStateActive = 0x1;
        private const uint ClsctxAll = 0x17;
        private const uint StreamFlagsLoopback = 0x00020000;
        private const uint BufferFlagsSilent = 0x2;
        private const int AudclntSharemodeShared = 0;

        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        private class MMDeviceEnumeratorCom { }

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceEnumerator
        {
            [PreserveSig] int EnumAudioEndpoints(DataFlow dataFlow, uint stateMask, out IMMDeviceCollection devices);
            [PreserveSig] int GetDefaultAudioEndpoint(DataFlow dataFlow, Role role, out IMMDevice endpoint);
            [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
            [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr client);
            [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr client);
        }

        [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceCollection
        {
            [PreserveSig] int GetCount(out uint count);
            [PreserveSig] int Item(uint index, out IMMDevice device);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDevice
        {
            [PreserveSig] int Activate(ref Guid iid, uint clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
            [PreserveSig] int OpenPropertyStore(uint access, out IPropertyStore properties);
            [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
            [PreserveSig] int GetState(out uint state);
        }

        [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPropertyStore
        {
            [PreserveSig] int GetCount(out uint count);
            [PreserveSig] int GetAt(uint index, out PropertyKey key);
            [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
            [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant value);
            [PreserveSig] int Commit();
        }

        [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioClient
        {
            [PreserveSig] int Initialize(int shareMode, uint streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr sessionGuid);
            [PreserveSig] int GetBufferSize(out uint frames);
            [PreserveSig] int GetStreamLatency(out long latency);
            [PreserveSig] int GetCurrentPadding(out uint frames);
            [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
            [PreserveSig] int GetMixFormat(out IntPtr format);
            [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
            [PreserveSig] int Start();
            [PreserveSig] int Stop();
            [PreserveSig] int Reset();
            [PreserveSig] int SetEventHandle(IntPtr eventHandle);
            [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
        }

        [ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioCaptureClient
        {
            [PreserveSig] int GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devicePosition, out ulong qpcPosition);
            [PreserveSig] int ReleaseBuffer(uint frames);
            [PreserveSig] int GetNextPacketSize(out uint frames);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PropertyKey
        {
            public Guid FormatId;
            public uint PropertyId;
        }

        /// <summary>PROPVARIANT: 24 bytes on x64; only VT_LPWSTR is read.</summary>
        [StructLayout(LayoutKind.Explicit, Size = 24)]
        private struct PropVariant
        {
            [FieldOffset(0)] public ushort VarType;
            [FieldOffset(8)] public IntPtr Pointer;
        }

        [DllImport("ole32.dll")] private static extern int PropVariantClear(ref PropVariant value);

        private static readonly Guid IidAudioClient = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
        private static readonly Guid IidAudioCaptureClient = new("C8ADBD64-E71E-48A0-A4DE-185C395CD317");
        private static PropertyKey FriendlyNameKey = new() { FormatId = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), PropertyId = 14 };
        private static PropertyKey DeviceDescKey = new() { FormatId = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), PropertyId = 2 };
        private static readonly Guid SubtypeFloat = new("00000003-0000-0010-8000-00AA00389B71");
        private static readonly Guid SubtypePcm = new("00000001-0000-0010-8000-00AA00389B71");

        private static void Check(int hr, string what)
        {
            if (hr < 0) throw new InvalidOperationException($"{what} failed (0x{hr:X8})");
        }

        #endregion

        /// <summary>
        /// An endpoint as Windows lists it, with its shared-mode format. <paramref name="Name"/> is the full name
        /// ("Speakers (Realtek(R) Audio)"), <paramref name="ShortName"/> the endpoint's own ("Speakers").
        /// </summary>
        internal sealed record Endpoint(string Id, string Name, string ShortName, DataFlow Flow, int Channels, int SampleRate, bool IsDefault);

        /// <summary>The audio format of a stream: the sample type and where each channel's speaker is.</summary>
        internal sealed record StreamFormat(int SampleRate, int Channels, int BitsPerSample, bool Float, uint ChannelMask);

        /// <summary>Every active playback and recording endpoint. Throws when Windows audio can't be reached.</summary>
        public static List<Endpoint> ListEndpoints()
        {
            var list = new List<Endpoint>();
            var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
            try
            {
                string? defaultRender = null;
                if (enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia, out var def) >= 0)
                {
                    def.GetId(out defaultRender);
                    Marshal.ReleaseComObject(def);
                }
                foreach (var flow in new[] { DataFlow.Render, DataFlow.Capture })
                {
                    Check(enumerator.EnumAudioEndpoints(flow, DeviceStateActive, out var devices), "Listing audio devices");
                    try
                    {
                        devices.GetCount(out uint count);
                        for (uint i = 0; i < count; i++)
                        {
                            if (devices.Item(i, out var device) < 0) continue;
                            try
                            {
                                device.GetId(out string id);
                                string name = Property(device, ref FriendlyNameKey) ?? id;
                                string shortName = Property(device, ref DeviceDescKey) ?? name;
                                var format = MixFormat(device);
                                list.Add(new Endpoint(id, name, shortName, flow, format?.Channels ?? 0, format?.SampleRate ?? 0, id == defaultRender));
                            }
                            catch { }
                            finally { Marshal.ReleaseComObject(device); }
                        }
                    }
                    finally { Marshal.ReleaseComObject(devices); }
                }
            }
            finally { Marshal.ReleaseComObject(enumerator); }
            return list;
        }

        /// <summary>The id of Windows' default output device right now (null when there is none). Any thread.</summary>
        public static string? DefaultRenderId()
        {
            var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
            try
            {
                if (enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia, out var device) < 0) return null;
                try { return device.GetId(out string id) >= 0 ? id : null; }
                finally { Marshal.ReleaseComObject(device); }
            }
            finally { Marshal.ReleaseComObject(enumerator); }
        }

        private static string? Property(IMMDevice device, ref PropertyKey key)
        {
            if (device.OpenPropertyStore(0 /* STGM_READ */, out var store) < 0) return null;
            try
            {
                if (store.GetValue(ref key, out var value) < 0) return null;
                try { return value.VarType == 31 /* VT_LPWSTR */ && Marshal.PtrToStringUni(value.Pointer) is { Length: > 0 } text ? text : null; }
                finally { PropVariantClear(ref value); }
            }
            finally { Marshal.ReleaseComObject(store); }
        }

        private static StreamFormat? MixFormat(IMMDevice device)
        {
            var iid = IidAudioClient;
            if (device.Activate(ref iid, ClsctxAll, IntPtr.Zero, out object o) < 0) return null;
            var client = (IAudioClient)o;
            try
            {
                if (client.GetMixFormat(out IntPtr p) < 0 || p == IntPtr.Zero) return null;
                try { return ReadFormat(p); }
                finally { Marshal.FreeCoTaskMem(p); }
            }
            finally { Marshal.ReleaseComObject(client); }
        }

        /// <summary>WAVEFORMATEX / WAVEFORMATEXTENSIBLE (channel mask at 20, sub-format at 24).</summary>
        private static StreamFormat ReadFormat(IntPtr p)
        {
            ushort tag = (ushort)Marshal.ReadInt16(p, 0);
            int channels = Marshal.ReadInt16(p, 2);
            int rate = Marshal.ReadInt32(p, 4);
            int bits = Marshal.ReadInt16(p, 14);
            int extra = Marshal.ReadInt16(p, 16);
            bool isFloat = tag == 3;
            uint mask = 0;
            if (tag == 0xFFFE && extra >= 22)
            {
                mask = (uint)Marshal.ReadInt32(p, 20);
                var sub = Marshal.PtrToStructure<Guid>(p + 24);
                isFloat = sub == SubtypeFloat;
                if (!isFloat && sub != SubtypePcm) bits = 0;   // something else (compressed): not supported
            }
            else if (tag != 1 && tag != 3) bits = 0;
            return new StreamFormat(rate, channels, bits, isFloat, mask);
        }

        /// <summary>
        /// Records one endpoint on its own thread until <see cref="Stop"/>. Each block arrives as interleaved floats
        /// (converted from 16/24/32-bit PCM when needed); silent packets arrive as zeros.
        /// </summary>
        internal sealed class Recorder : IDisposable
        {
            private readonly string _id;
            private readonly bool _loopback;
            private readonly Action<StreamFormat> _onStarted;
            private readonly Action<float[], int> _onData;
            private readonly Action<string?> _onStopped;
            private readonly Thread _thread;
            private volatile bool _stop;

            /// <param name="onStarted">Once, with the stream's format, before any data.</param>
            /// <param name="onData">Each block (the array is reused: copy what you keep), sample count.</param>
            /// <param name="onStopped">At the end, with the error that stopped it (null when <see cref="Stop"/> did).</param>
            public Recorder(string id, bool loopback, Action<StreamFormat> onStarted, Action<float[], int> onData, Action<string?> onStopped)
            {
                _id = id;
                _loopback = loopback;
                _onStarted = onStarted;
                _onData = onData;
                _onStopped = onStopped;
                _thread = new Thread(Run) { IsBackground = true, Name = "Whales radar audio", Priority = ThreadPriority.AboveNormal };
                _thread.SetApartmentState(ApartmentState.MTA);
            }

            public void Start() => _thread.Start();

            /// <summary>Asks the thread to finish and waits up to a second for it.</summary>
            public void Stop()
            {
                _stop = true;
                if (_thread.IsAlive && Thread.CurrentThread != _thread) _thread.Join(1000);
            }

            public void Dispose() => Stop();

            private void Run()
            {
                string? error = null;
                IMMDeviceEnumerator? enumerator = null;
                IMMDevice? device = null;
                IAudioClient? client = null;
                IAudioCaptureClient? capture = null;
                IntPtr mix = IntPtr.Zero;
                try
                {
                    enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
                    Check(enumerator.GetDevice(_id, out device), "Opening the audio device");
                    var iid = IidAudioClient;
                    Check(device.Activate(ref iid, ClsctxAll, IntPtr.Zero, out object o), "Starting the audio client");
                    client = (IAudioClient)o;
                    Check(client.GetMixFormat(out mix), "Reading the audio format");
                    var format = ReadFormat(mix);
                    if (format.BitsPerSample is not (16 or 24 or 32) || (format.Float && format.BitsPerSample != 32))
                        throw new InvalidOperationException("its audio format isn't PCM or float");
                    // Shared mode, 100 ms buffer, read every 5 ms (loopback has no event callback on older Windows)
                    Check(client.Initialize(AudclntSharemodeShared, _loopback ? StreamFlagsLoopback : 0, 1_000_000, 0, mix, IntPtr.Zero),
                        "Opening the audio stream");
                    var cid = IidAudioCaptureClient;
                    Check(client.GetService(ref cid, out object c), "Opening the capture service");
                    capture = (IAudioCaptureClient)c;
                    Check(client.Start(), "Starting the recording");
                    if (!_stop) _onStarted(format);

                    var block = new float[format.SampleRate / 10 * Math.Max(1, format.Channels)];
                    int bytesPerSample = format.BitsPerSample / 8;
                    while (!_stop)
                    {
                        Thread.Sleep(5);
                        while (!_stop)
                        {
                            Check(capture.GetNextPacketSize(out uint packet), "Reading audio");
                            if (packet == 0) break;
                            Check(capture.GetBuffer(out IntPtr data, out uint frames, out uint flags, out _, out _), "Reading audio");
                            try
                            {
                                int count = (int)frames * format.Channels;
                                if (block.Length < count) block = new float[count];
                                if ((flags & BufferFlagsSilent) != 0 || data == IntPtr.Zero) Array.Clear(block, 0, count);
                                else Convert(data, count, format, bytesPerSample, block);
                                if (count > 0) _onData(block, count);
                            }
                            finally { capture.ReleaseBuffer(frames); }
                        }
                    }
                    client.Stop();
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                }
                finally
                {
                    if (mix != IntPtr.Zero) Marshal.FreeCoTaskMem(mix);
                    if (capture != null) Marshal.ReleaseComObject(capture);
                    if (client != null) Marshal.ReleaseComObject(client);
                    if (device != null) Marshal.ReleaseComObject(device);
                    if (enumerator != null) Marshal.ReleaseComObject(enumerator);
                }
                try { _onStopped(_stop ? null : error ?? "the recording ended"); } catch { }
            }

            private static unsafe void Convert(IntPtr data, int count, StreamFormat f, int bytesPerSample, float[] block)
            {
                byte* p = (byte*)data;
                if (f.Float)
                {
                    // A NaN or infinity (a broken driver or plugin) would stay in the filters for good: drop it
                    float* src = (float*)p;
                    for (int i = 0; i < count; i++) block[i] = float.IsFinite(src[i]) ? src[i] : 0f;
                    return;
                }
                switch (bytesPerSample)
                {
                    case 2:
                        for (int i = 0; i < count; i++) block[i] = ((short*)p)[i] / 32768f;
                        break;
                    case 3:
                        for (int i = 0; i < count; i++)
                        {
                            byte* s = p + i * 3;
                            int v = s[0] | s[1] << 8 | (sbyte)s[2] << 16;
                            block[i] = v / 8388608f;
                        }
                        break;
                    default:
                        for (int i = 0; i < count; i++) block[i] = ((int*)p)[i] / 2147483648f;
                        break;
                }
            }
        }
    }
}
