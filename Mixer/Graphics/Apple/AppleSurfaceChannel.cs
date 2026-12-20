#if !WINDOWS
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using HaishinKit.Mixer.Video;

namespace HaishinKit.Mixer.Graphics;

/// <summary>Nonblocking IOSurface transfer between dedicated, trusted Mach endpoints supplied by the host.</summary>
/// <remarks>Use task-local names for the destination send right and receiver's receive right.
/// The host authenticates the peer and handles acknowledgements. Hold the producer frame until
/// the peer acknowledges completion. The sequence value identifies the frame for that acknowledgement.</remarks>
public static unsafe class AppleSurfaceChannel
{
    private const string SystemLibrary = "/usr/lib/libSystem.B.dylib";
    private const uint Complex = 0x80000000, CopySend = 19, ReceivedSend = 17;
    private const uint Protocol = 0x484b5301; // HKS, version 1

    // mach_msg_header_t, mach_msg_body_t, one mach_msg_port_descriptor_t, then our payload.
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct Message
    {
        public uint Bits, Size, Remote, Local, Voucher, Id;
        public uint Count, Surface, Pad;
        public ushort Reserved;
        public byte Disposition, DescriptorType;
        public int Width, Height, Hlg;
        public long Sequence;
    }

    /// <summary>Returns false if the receiver's queue is full. Does not consume either input.</summary>
    public static bool TrySend(uint destination, AppleVideoFrame frame, long sequence)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (destination is 0 or uint.MaxValue) throw new ArgumentOutOfRangeException(nameof(destination));
        using var right = frame.ExportMachPort();
        var message = new Message
        {
            Bits = Complex | CopySend, Size = (uint)sizeof(Message), Remote = destination, Id = Protocol,
            Count = 1, Surface = (uint)right.DangerousGetHandle(), Disposition = (byte)CopySend,
            Width = frame.Width, Height = frame.Height, Hlg = frame.Format == VideoLayerFormat.P010HlgBt2020 ? 1 : 0,
            Sequence = sequence
        };
        int status = mach_msg(&message, 0x01 | 0x10, message.Size, 0, 0, 0, 0);
        if (status == 0x10000004) // MACH_SEND_TIMED_OUT
        {
            // On timeout Mach returns the copied rights in a pseudo-received
            // message. These are additional to the caller's original rights.
            mach_msg_destroy(&message);
            return false;
        }
        if (status != 0) throw new IOException($"Mach send failed (0x{status:x}).");
        return true;
    }

    /// <summary>Returns false for an empty queue. Dispose the returned frame after consumption.</summary>
    public static bool TryReceive(uint receiver, [NotNullWhen(true)] out AppleVideoFrame? frame, out long sequence)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
        if (receiver is 0 or uint.MaxValue) throw new ArgumentOutOfRangeException(nameof(receiver));
        frame = null;
        sequence = 0;
        // Include space for the kernel's message trailer.
        byte* buffer = stackalloc byte[sizeof(Message) + 128];
        var message = (Message*)buffer;
        int status = mach_msg(message, 0x02 | 0x100, 0, (uint)(sizeof(Message) + 128), receiver, 0, 0);
        if (status == 0x10004003) return false;
        if (status != 0) throw new IOException($"Mach receive failed (0x{status:x}).");
        try
        {
            if (message->Id != Protocol || message->Size != sizeof(Message) || (message->Bits & Complex) == 0 ||
                message->Count != 1 || message->DescriptorType != 0 || message->Disposition != ReceivedSend ||
                message->Hlg is not (0 or 1)) throw new InvalidDataException("Invalid IOSurface message.");
            frame = AppleVideoFrame.ImportMachPort(message->Surface, message->Width, message->Height,
                message->Hlg == 1 ? VideoLayerFormat.P010HlgBt2020 : VideoLayerFormat.Nv12Bt601);
            sequence = message->Sequence;
            return true;
        }
        finally { mach_msg_destroy(message); } // Release all transferred rights, even on malformed input.
    }

    [DllImport(SystemLibrary)]
    private static extern int mach_msg(Message* message, uint options, uint sendBytes, uint receiveBytes, uint receiver, uint timeout, uint notify);
    [DllImport(SystemLibrary)]
    private static extern void mach_msg_destroy(Message* message);
}
#endif
