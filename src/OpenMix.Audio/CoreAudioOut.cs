using System.Runtime.InteropServices;

namespace OpenMix.Audio;

/// <summary>CoreAudio output for macOS: the system's default-output AudioUnit pulls float32 stereo frames from
/// <see cref="MixEngine.Read"/> on its own realtime thread. This replaces NAudio's WaveOutEvent (Playback.cs),
/// which is Windows-only; everything else in OpenMix.Audio is plain managed DSP and shared by both platforms.</summary>
internal sealed class CoreAudioOut : IDisposable
{
    const string AudioToolbox = "/System/Library/Frameworks/AudioToolbox.framework/AudioToolbox";

    // ---- AudioToolbox interop (AudioUnit API) ---------------------------------

    [StructLayout(LayoutKind.Sequential)]
    struct AudioComponentDescription
    {
        public uint ComponentType, ComponentSubType, ComponentManufacturer, ComponentFlags, ComponentFlagsMask;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct AudioStreamBasicDescription
    {
        public double SampleRate;
        public uint FormatID, FormatFlags, BytesPerPacket, FramesPerPacket, BytesPerFrame, ChannelsPerFrame, BitsPerChannel, Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct AURenderCallbackStruct
    {
        public IntPtr InputProc;
        public IntPtr InputProcRefCon;
    }

    // AudioBufferList { UInt32 mNumberBuffers; AudioBuffer mBuffers[1]; } with AudioBuffer { UInt32 mNumberChannels; UInt32 mDataByteSize; void *mData; }
    [StructLayout(LayoutKind.Sequential)]
    struct AudioBufferList
    {
        public uint NumberBuffers;
        public AudioBuffer Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct AudioBuffer
    {
        public uint NumberChannels;
        public uint DataByteSize;
        public IntPtr Data;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate int AURenderCallback(IntPtr inRefCon, IntPtr ioActionFlags, IntPtr inTimeStamp, uint inBusNumber, uint inNumberFrames, IntPtr ioData);

    [DllImport(AudioToolbox)]
    static extern IntPtr AudioComponentFindNext(IntPtr inComponent, ref AudioComponentDescription inDesc);

    [DllImport(AudioToolbox)]
    static extern int AudioComponentInstanceNew(IntPtr inComponent, out IntPtr outInstance);

    [DllImport(AudioToolbox)]
    static extern int AudioUnitSetProperty(IntPtr inUnit, uint inID, uint inScope, uint inElement, ref AudioStreamBasicDescription inData, uint inDataSize);

    [DllImport(AudioToolbox)]
    static extern int AudioUnitSetProperty(IntPtr inUnit, uint inID, uint inScope, uint inElement, ref AURenderCallbackStruct inData, uint inDataSize);

    [DllImport(AudioToolbox)]
    static extern int AudioUnitSetProperty(IntPtr inUnit, uint inID, uint inScope, uint inElement, ref uint inData, uint inDataSize);

    [DllImport(AudioToolbox)]
    static extern int AudioUnitInitialize(IntPtr inUnit);

    [DllImport(AudioToolbox)]
    static extern int AudioOutputUnitStart(IntPtr inUnit);

    [DllImport(AudioToolbox)]
    static extern int AudioOutputUnitStop(IntPtr inUnit);

    [DllImport(AudioToolbox)]
    static extern int AudioUnitUninitialize(IntPtr inUnit);

    [DllImport(AudioToolbox)]
    static extern int AudioComponentInstanceDispose(IntPtr inUnit);

    // four-character codes
    static uint FourCC(string s) => (uint)(s[0] << 24 | s[1] << 16 | s[2] << 8 | s[3]);

    const uint kAudioUnitType_Output = 0x61756F75;           // 'auou'
    const uint kAudioUnitSubType_DefaultOutput = 0x64656620; // 'def '
    const uint kAudioUnitManufacturer_Apple = 0x6170706C;    // 'appl'
    const uint kAudioUnitScope_Global = 0;
    const uint kAudioUnitScope_Input = 1;
    const uint kAudioUnitProperty_MaximumFramesPerSlice = 14;
    const uint kAudioUnitProperty_SetRenderCallback = 23;
    const uint kAudioUnitProperty_StreamFormat = 8;
    const uint kAudioFormatLinearPCM = 0x6C70636D;           // 'lpcm'
    const uint kAudioFormatFlagIsFloat = 1;
    const uint kAudioFormatFlagIsPacked = 8;

    const int MaxFrames = 8192;                              // plenty above the default 4096-frame slice

    readonly MixEngine _mix;
    readonly float[] _scratch = new float[MaxFrames * 2];
    readonly AURenderCallback _callback;                     // kept alive for the native function pointer
    IntPtr _unit;
    bool _running;

    public bool Mute { get; set; }

    public CoreAudioOut(MixEngine mix)
    {
        _mix = mix;
        _callback = Render;

        var desc = new AudioComponentDescription
        {
            ComponentType = kAudioUnitType_Output,
            ComponentSubType = kAudioUnitSubType_DefaultOutput,
            ComponentManufacturer = kAudioUnitManufacturer_Apple,
        };
        IntPtr comp = AudioComponentFindNext(IntPtr.Zero, ref desc);
        if (comp == IntPtr.Zero) throw new InvalidOperationException("no default audio output unit");
        Check(AudioComponentInstanceNew(comp, out _unit), "AudioComponentInstanceNew");
        try
        {
            // Client-side format: interleaved float32 stereo at MixEngine's sample rate. The output unit converts
            // to whatever the device runs at.
            var fmt = new AudioStreamBasicDescription
            {
                SampleRate = mix.SampleRate,
                FormatID = kAudioFormatLinearPCM,
                FormatFlags = kAudioFormatFlagIsFloat | kAudioFormatFlagIsPacked,
                BytesPerPacket = 8,
                FramesPerPacket = 1,
                BytesPerFrame = 8,
                ChannelsPerFrame = 2,
                BitsPerChannel = 32,
            };
            Check(AudioUnitSetProperty(_unit, kAudioUnitProperty_StreamFormat, kAudioUnitScope_Input, 0, ref fmt, (uint)Marshal.SizeOf<AudioStreamBasicDescription>()), "stream format");

            uint maxFrames = MaxFrames;
            AudioUnitSetProperty(_unit, kAudioUnitProperty_MaximumFramesPerSlice, kAudioUnitScope_Global, 0, ref maxFrames, sizeof(uint));

            var cb = new AURenderCallbackStruct { InputProc = Marshal.GetFunctionPointerForDelegate(_callback), InputProcRefCon = IntPtr.Zero };
            Check(AudioUnitSetProperty(_unit, kAudioUnitProperty_SetRenderCallback, kAudioUnitScope_Input, 0, ref cb, (uint)Marshal.SizeOf<AURenderCallbackStruct>()), "render callback");
            Check(AudioUnitInitialize(_unit), "AudioUnitInitialize");
        }
        catch
        {
            AudioComponentInstanceDispose(_unit); _unit = IntPtr.Zero;
            throw;
        }
    }

    public void Start()
    {
        if (_unit == IntPtr.Zero || _running) return;
        Check(AudioOutputUnitStart(_unit), "AudioOutputUnitStart");
        _running = true;
    }

    public void Stop()
    {
        if (_unit == IntPtr.Zero || !_running) return;
        AudioOutputUnitStop(_unit);
        _running = false;
    }

    // Called on CoreAudio's realtime thread. Fill the unit's buffer (interleaved L,R floats) from the mix.
    int Render(IntPtr inRefCon, IntPtr ioActionFlags, IntPtr inTimeStamp, uint inBusNumber, uint inNumberFrames, IntPtr ioData)
    {
        try
        {
            var abl = Marshal.PtrToStructure<AudioBufferList>(ioData);
            if (abl.NumberBuffers == 0 || abl.Buffer.Data == IntPtr.Zero) return 0;
            int samples = (int)Math.Min(inNumberFrames, MaxFrames) * 2;
            int fits = (int)(abl.Buffer.DataByteSize / sizeof(float)) & ~1;
            if (samples > fits)
            {
                samples = fits;
                Array.Clear(_scratch, 0, _scratch.Length);
            }
            _mix.Read(_scratch, 0, samples);          // endless stream
            if (Mute) Array.Clear(_scratch, 0, samples);
            Marshal.Copy(_scratch, 0, abl.Buffer.Data, samples);
            return 0;
        }
        catch { return 0; }                           // never throw across the native callback boundary
    }

    static void Check(int status, string what)
    {
        if (status != 0) throw new InvalidOperationException($"{what} failed (OSStatus {status})");
    }

    public void Dispose()
    {
        if (_unit == IntPtr.Zero) return;
        try { Stop(); } catch { }
        try { AudioUnitUninitialize(_unit); } catch { }
        try { AudioComponentInstanceDispose(_unit); } catch { }
        _unit = IntPtr.Zero;
    }
}
