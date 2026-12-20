using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace HaishinKit.Mixer.Devices.Android;

public sealed record AndroidDevice(string Serial, string Model, ulong Transport, bool Authorized)
{
    public string Label => $"{Model} ({Serial})";
}

internal static class AndroidAdb
{
    public static async Task<AndroidDevice[]> DevicesAsync(CancellationToken token, int port = 5037)
    {
        if (Encoding.ASCII.GetString(await QueryAsync("host:version", token, port)) != "0029")
            throw new InvalidDataException("Android Platform-Tools: unsupported ADB server protocol.");
        return ParseDevices(await QueryAsync("host:track-devices-proto-binary", token, port));
    }

    internal static AndroidDevice[] ParseDevices(ReadOnlyMemory<byte> data)
    {
        var devices = new List<AndroidDevice>();
        foreach (var field in Fields(data))
        {
            if (field.Tag != 1 || field.Wire != 2)
                continue;
            string serial = "", model = "";
            ulong state = 0, connection = 0, transport = 0;
            foreach (var property in Fields(field.Bytes))
            {
                if (property.Wire == 0)
                {
                    if (property.Tag == 2) state = property.Value;
                    if (property.Tag == 7) connection = property.Value;
                    if (property.Tag == 10) transport = property.Value;
                }
                else if (property.Wire == 2 && property.Bytes.Length <= 256)
                {
                    if (property.Tag == 1) serial = Encoding.UTF8.GetString(property.Bytes.Span);
                    if (property.Tag == 5) model = Encoding.UTF8.GetString(property.Bytes.Span).Replace('_', ' ');
                }
            }
            if (connection == 1 && transport != 0 && serial.Length > 0 &&
                serial.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_'))
                devices.Add(new(serial, model.Length == 0 ? "Android" : model, transport, state == 8));
        }
        if (devices.Count > 256 || devices.Select(d => d.Serial).Distinct(StringComparer.Ordinal).Count() != devices.Count ||
            devices.Select(d => d.Transport).Distinct().Count() != devices.Count)
            throw new InvalidDataException("Ambiguous Android USB devices.");
        return devices.ToArray();
    }

    private static List<(ulong Tag, ulong Wire, ulong Value, ReadOnlyMemory<byte> Bytes)> Fields(ReadOnlyMemory<byte> bytes)
    {
        var fields = new List<(ulong, ulong, ulong, ReadOnlyMemory<byte>)>();
        int offset = 0;
        while (offset < bytes.Length)
        {
            if (fields.Count == 4096)
                throw new InvalidDataException("Too many ADB fields.");
            ulong key = Varint();
            ulong wire = key & 7;
            if (key < 8 || wire is not (0 or 1 or 2 or 5))
                throw new InvalidDataException("Invalid ADB field.");
            ulong value = wire is 0 or 2 ? Varint() : 0;
            ulong length = wire switch { 1 => 8, 2 => value, 5 => 4, _ => 0 };
            if (length > (ulong)(bytes.Length - offset))
                throw new InvalidDataException("Incomplete ADB field.");
            fields.Add((key >> 3, wire, value, bytes.Slice(offset, (int)length)));
            offset += (int)length;
        }
        return fields;

        ulong Varint()
        {
            ulong value = 0;
            for (int shift = 0; shift <= 63; shift += 7)
            {
                if (offset >= bytes.Length)
                    break;
                byte part = bytes.Span[offset++];
                if (shift == 63 && part > 1)
                    break;
                value |= (ulong)(part & 127) << shift;
                if (part < 128)
                    return value;
            }
            throw new InvalidDataException("Invalid ADB integer.");
        }
    }

    private static async Task<byte[]> QueryAsync(string service, CancellationToken token, int port)
    {
        using var deadline = Deadline(token, 3);
        using var stream = await OpenAsync(null, service, deadline.Token, port);
        string hex = Encoding.ASCII.GetString(await ReadAsync(stream, 4, deadline.Token));
        if (!int.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int length))
            throw new InvalidDataException("Invalid ADB reply length.");
        return await ReadAsync(stream, length, deadline.Token);
    }

    public static async Task<NetworkStream> OpenAsync(ulong? transport, string service, CancellationToken token, int port = 5037)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            using var deadline = Deadline(token, 3);
            await socket.ConnectAsync(IPAddress.Loopback, port, deadline.Token);
            var stream = new NetworkStream(socket, ownsSocket: true);
            if (transport is { } id)
                await RequestAsync(stream, $"host:transport-id:{id.ToString(CultureInfo.InvariantCulture)}", deadline.Token);
            await RequestAsync(stream, service, deadline.Token);
            return stream;
        }
        catch { socket.Dispose(); throw; }
    }

    private static async Task RequestAsync(NetworkStream stream, string service, CancellationToken token)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(service);
        await stream.WriteAsync(Encoding.ASCII.GetBytes(bytes.Length.ToString("X4", CultureInfo.InvariantCulture)), token);
        await stream.WriteAsync(bytes, token);
        byte[] reply = await ReadAsync(stream, 4, token);
        if (!"OKAY"u8.SequenceEqual(reply))
            throw new IOException("ADB refused the selected USB operation.");
    }

    public static async Task PushAsync(ulong transport, string path, byte[] bytes, CancellationToken token, int port = 5037)
    {
        using var deadline = Deadline(token, 8);
        using var stream = await OpenAsync(transport, "sync:", deadline.Token, port);
        var destination = Encoding.ASCII.GetBytes(path + ",33152");
        await WriteAsync("SEND", destination);
        for (int offset = 0; offset < bytes.Length; offset += 65536)
            await WriteAsync("DATA", bytes.AsMemory(offset, Math.Min(65536, bytes.Length - offset)));
        await WriteAsync("DONE", ReadOnlyMemory<byte>.Empty);
        byte[] reply = await ReadAsync(stream, 8, deadline.Token);
        if (!"OKAY\0\0\0\0"u8.SequenceEqual(reply))
            throw new IOException("Unable to transfer the Android capture server.");

        async Task WriteAsync(string kind, ReadOnlyMemory<byte> data)
        {
            var header = new byte[8];
            Encoding.ASCII.GetBytes(kind, header);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), data.Length);
            await stream.WriteAsync(header, deadline.Token);
            await stream.WriteAsync(data, deadline.Token);
        }
    }

    public static async Task<byte[]> ReadAsync(Stream stream, int count, CancellationToken token)
    {
        var bytes = new byte[count];
        await stream.ReadExactlyAsync(bytes, token);
        return bytes;
    }

    public static CancellationTokenSource Deadline(CancellationToken token, int seconds)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(seconds));
        return deadline;
    }
}
