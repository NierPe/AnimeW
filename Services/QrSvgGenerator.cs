using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace AnimeW.Services;

public static class LanQrHelper
{
    public static List<string> GetLocalLanUrls(int port)
    {
        var urls = new List<string>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                var props = ni.GetIPProperties();
                foreach (var ua in props.UnicastAddresses)
                {
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ua.Address))
                    {
                        var ip = ua.Address.ToString();
                        if (ip.StartsWith("169.254.", StringComparison.Ordinal)) continue;
                        urls.Add($"http://{ip}:{port}");
                    }
                }
            }
        }
        catch { }

        if (urls.Count == 0)
        {
            urls.Add($"http://127.0.0.1:{port}");
        }

        return urls.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    // ISO/IEC 18004 QR Code Version 3-L (29x29, up to 53 UTF-8 bytes) -> crisp SVG
    public static string GenerateSvg(string text)
    {
        var payload = Encoding.UTF8.GetBytes(text ?? string.Empty);
        if (payload.Length > 53)
        {
            payload = payload[..53];
        }

        const int size = 29; // Version 3
        const int dataCodewords = 55;
        const int ecCodewords = 15;

        // 1. Encode byte mode bitstream: 0100 + 8-bit length + bytes + terminator + pad
        var bits = new List<int>(dataCodewords * 8);
        AppendBits(bits, 0b0100, 4);
        AppendBits(bits, payload.Length, 8);
        foreach (var b in payload)
            AppendBits(bits, b, 8);

        var maxBits = dataCodewords * 8;
        var term = Math.Min(4, maxBits - bits.Count);
        AppendBits(bits, 0, term);
        while (bits.Count % 8 != 0)
            bits.Add(0);

        byte[] padBytes = [0xEC, 0x11];
        var padIdx = 0;
        while (bits.Count < maxBits)
        {
            AppendBits(bits, padBytes[padIdx % 2], 8);
            padIdx++;
        }

        var data = new byte[dataCodewords];
        for (var i = 0; i < dataCodewords; i++)
        {
            var val = 0;
            for (var j = 0; j < 8; j++)
                val = (val << 1) | bits[i * 8 + j];
            data[i] = (byte)val;
        }

        // 2. Reed-Solomon EC over GF(256) with 0x11D
        var ec = ComputeReedSolomon(data, ecCodewords);
        var allCodewords = new byte[dataCodewords + ecCodewords];
        Buffer.BlockCopy(data, 0, allCodewords, 0, dataCodewords);
        Buffer.BlockCopy(ec, 0, allCodewords, dataCodewords, ecCodewords);

        // 3. Build function patterns
        var modules = new bool[size, size];
        var isFunction = new bool[size, size];

        PlaceFinder(modules, isFunction, 0, 0, size);
        PlaceFinder(modules, isFunction, size - 7, 0, size);
        PlaceFinder(modules, isFunction, 0, size - 7, size);
        PlaceAlignment(modules, isFunction, 22, 22);

        for (var i = 8; i < size - 8; i++)
        {
            SetFunctionModule(modules, isFunction, 6, i, i % 2 == 0);
            SetFunctionModule(modules, isFunction, i, 6, i % 2 == 0);
        }

        // Reserve format info areas & dark module
        for (var i = 0; i <= 8; i++)
        {
            if (i != 6)
            {
                isFunction[8, i] = true;
                isFunction[i, 8] = true;
            }
        }
        for (var i = 0; i < 8; i++)
        {
            isFunction[size - 1 - i, 8] = true;
            isFunction[8, size - 1 - i] = true;
        }
        SetFunctionModule(modules, isFunction, size - 8, 8, true);

        // 4. Zig-zag data placement + Mask 0 ((r + c) % 2 == 0)
        var bitIdx = 0;
        var totalBits = allCodewords.Length * 8;
        var upward = true;

        for (var right = size - 1; right >= 1; right -= 2)
        {
            if (right == 6) right = 5;
            for (var vert = 0; vert < size; vert++)
            {
                var r = upward ? (size - 1 - vert) : vert;
                for (var j = 0; j < 2; j++)
                {
                    var c = right - j;
                    if (isFunction[r, c]) continue;

                    var dark = false;
                    if (bitIdx < totalBits)
                    {
                        dark = ((allCodewords[bitIdx >> 3] >> (7 - (bitIdx & 7))) & 1) != 0;
                        bitIdx++;
                    }
                    if ((r + c) % 2 == 0) dark = !dark;
                    modules[r, c] = dark;
                }
            }
            upward = !upward;
        }

        // 5. Write Format Information (Level L = 01, Mask 0 = 000 -> data = 0b01000 = 8)
        var formatBits = ComputeFormatBits(0b01_000);
        for (var i = 0; i <= 5; i++) SetFunctionModule(modules, isFunction, 8, i, ((formatBits >> i) & 1) != 0);
        SetFunctionModule(modules, isFunction, 8, 7, ((formatBits >> 6) & 1) != 0);
        SetFunctionModule(modules, isFunction, 8, 8, ((formatBits >> 7) & 1) != 0);
        SetFunctionModule(modules, isFunction, 7, 8, ((formatBits >> 8) & 1) != 0);
        for (var i = 9; i < 15; i++) SetFunctionModule(modules, isFunction, 14 - i, 8, ((formatBits >> i) & 1) != 0);

        for (var i = 0; i < 8; i++) SetFunctionModule(modules, isFunction, 8, size - 1 - i, ((formatBits >> i) & 1) != 0);
        for (var i = 8; i < 15; i++) SetFunctionModule(modules, isFunction, size - 15 + i, 8, ((formatBits >> i) & 1) != 0);

        // 6. Render SVG with 3-module quiet zone
        const int border = 3;
        const int viewSize = size + border * 2;
        var sb = new StringBuilder(4096);
        sb.Append($"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 {viewSize} {viewSize}\" shape-rendering=\"crispEdges\">");
        sb.Append($"<rect width=\"{viewSize}\" height=\"{viewSize}\" rx=\"2\" fill=\"#ffffff\"/>");
        sb.Append("<path fill=\"#0b0d14\" d=\"");
        for (var r = 0; r < size; r++)
        {
            for (var c = 0; c < size; c++)
            {
                if (modules[r, c])
                {
                    sb.Append($"M{c + border},{r + border}h1v1h-1z");
                }
            }
        }
        sb.Append("\"/></svg>");
        return sb.ToString();
    }

    private static void AppendBits(List<int> list, int val, int count)
    {
        for (var i = count - 1; i >= 0; i--)
            list.Add((val >> i) & 1);
    }

    private static int ComputeFormatBits(int fiveBitData)
    {
        var rem = fiveBitData << 10;
        for (var i = 14; i >= 10; i--)
        {
            if (((rem >> i) & 1) != 0)
                rem ^= 0x537 << (i - 10);
        }
        return ((fiveBitData << 10) | rem) ^ 0x5412;
    }

    private static void SetFunctionModule(bool[,] modules, bool[,] isFunc, int r, int c, bool dark)
    {
        modules[r, c] = dark;
        isFunc[r, c] = true;
    }

    private static void PlaceFinder(bool[,] modules, bool[,] isFunc, int top, int left, int size)
    {
        for (var dr = -1; dr <= 7; dr++)
        {
            for (var dc = -1; dc <= 7; dc++)
            {
                var r = top + dr;
                var c = left + dc;
                if (r < 0 || r >= size || c < 0 || c >= size) continue;
                var inOuter = dr is >= 0 and <= 6 && dc is >= 0 and <= 6;
                var inWhite = dr is >= 1 and <= 5 && dc is >= 1 and <= 5;
                var inCenter = dr is >= 2 and <= 4 && dc is >= 2 and <= 4;
                SetFunctionModule(modules, isFunc, r, c, inOuter && (!inWhite || inCenter));
            }
        }
    }

    private static void PlaceAlignment(bool[,] modules, bool[,] isFunc, int centerR, int centerC)
    {
        for (var dr = -2; dr <= 2; dr++)
        {
            for (var dc = -2; dc <= 2; dc++)
            {
                var dist = Math.Max(Math.Abs(dr), Math.Abs(dc));
                SetFunctionModule(modules, isFunc, centerR + dr, centerC + dc, dist != 1);
            }
        }
    }

    private static byte[] ComputeReedSolomon(byte[] data, int degree)
    {
        var gen = new byte[degree];
        gen[degree - 1] = 1;
        var root = 1;
        for (var i = 0; i < degree; i++)
        {
            for (var j = 0; j < degree; j++)
            {
                gen[j] = GfMul(gen[j], (byte)root);
                if (j + 1 < degree) gen[j] ^= gen[j + 1];
            }
            root = GfMul((byte)root, 0x02);
        }

        var result = new byte[degree];
        foreach (var b in data)
        {
            var factor = (byte)(b ^ result[0]);
            Array.Copy(result, 1, result, 0, degree - 1);
            result[degree - 1] = 0;
            for (var j = 0; j < degree; j++)
                result[j] ^= GfMul(gen[j], factor);
        }
        return result;
    }

    private static byte GfMul(byte x, byte y)
    {
        var z = 0;
        for (var i = 7; i >= 0; i--)
        {
            z = (z << 1) ^ ((z >> 7) * 0x11D);
            z ^= ((y >> i) & 1) * x;
        }
        return (byte)z;
    }
}
