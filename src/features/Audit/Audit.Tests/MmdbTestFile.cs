// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Buffers.Binary;
using System.Collections;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Pole.Features.Audit.Tests;

/// <summary>
///     Writes a small IPv6 MMDB file (format 2.0, 32-bit records) for tests; IPv4 networks sit under <c>::/96</c>.
///     Values are strings, unsigned integers, maps and lists. Networks must not overlap.
/// </summary>
internal static class MmdbTestFile
{
    public static void Write(
        string path,
        string databaseType,
        DateTime builtAtUtc,
        params (string Network, IDictionary<string, object> Data)[] networks)
    {
        var root = new Node();
        var data = new MemoryStream();
        foreach (var (network, entry) in networks)
        {
            var parsed = IPNetwork.Parse(network);
            var bytes = new byte[16];
            var prefix = parsed.PrefixLength;
            if (parsed.BaseAddress.AddressFamily is AddressFamily.InterNetwork)
            {
                parsed.BaseAddress.GetAddressBytes().CopyTo(bytes, 12);
                prefix += 96;
            }
            else
            {
                parsed.BaseAddress.GetAddressBytes().CopyTo(bytes, 0);
            }

            var offset = (int)data.Length;
            Encode(data, entry);
            Insert(root, bytes, prefix, offset);
        }

        var nodes = new List<Node>();
        Number(root, nodes);
        var output = new MemoryStream();
        Span<byte> record = stackalloc byte[4];
        foreach (var node in nodes)
        {
            foreach (var (child, offset) in new[] { (node.Left, node.LeftData), (node.Right, node.RightData) })
            {
                var value = child is not null ? child.Number :
                    offset is { } dataOffset ? nodes.Count + 16 + dataOffset : nodes.Count;
                BinaryPrimitives.WriteUInt32BigEndian(record, (uint)value);
                output.Write(record);
            }
        }

        output.Write(new byte[16]);
        data.WriteTo(output);
        output.Write([0xAB, 0xCD, 0xEF, .. "MaxMind.com"u8]);
        Encode(
            output,
            new Dictionary<string, object>
            {
                ["node_count"] = (uint)nodes.Count,
                ["record_size"] = (ushort)32,
                ["ip_version"] = (ushort)6,
                ["database_type"] = databaseType,
                ["languages"] = new List<object> { "en" },
                ["binary_format_major_version"] = (ushort)2,
                ["binary_format_minor_version"] = (ushort)0,
                ["build_epoch"] = (ulong)new DateTimeOffset(builtAtUtc).ToUnixTimeSeconds(),
                ["description"] = new Dictionary<string, object> { ["en"] = "test" },
            });
        File.WriteAllBytes(path, output.ToArray());
    }

    private static void Insert(
        Node root,
        byte[] address,
        int prefix,
        int offset)
    {
        var node = root;
        for (var bit = 0; bit < prefix; bit++)
        {
            var right = (address[bit / 8] & (0x80 >> (bit % 8))) != 0;
            if (bit == prefix - 1)
            {
                if (right)
                    node.RightData = offset;
                else
                    node.LeftData = offset;
                return;
            }

            node = right ? node.Right ??= new Node() : node.Left ??= new Node();
        }
    }

    private static void Number(Node node, List<Node> nodes)
    {
        node.Number = nodes.Count;
        nodes.Add(node);
        if (node.Left is not null)
            Number(node.Left, nodes);
        if (node.Right is not null)
            Number(node.Right, nodes);
    }

    private static void Encode(Stream stream, object value)
    {
        switch (value)
        {
            case string text:
                var bytes = Encoding.UTF8.GetBytes(text);
                Control(stream, 2, bytes.Length);
                stream.Write(bytes);
                break;
            case ushort number:
                Unsigned(stream, 5, number);
                break;
            case uint number:
                Unsigned(stream, 6, number);
                break;
            case ulong number:
                Unsigned(stream, 9, number);
                break;
            case IDictionary<string, object> map:
                Control(stream, 7, map.Count);
                foreach (var (key, item) in map)
                {
                    Encode(stream, key);
                    Encode(stream, item);
                }

                break;
            case IList list:
                Control(stream, 11, list.Count);
                foreach (var item in list)
                    Encode(stream, item!);
                break;
            default:
                throw new ArgumentException($"Unsupported MMDB test value {value.GetType()}.", nameof(value));
        }
    }

    private static void Unsigned(
        Stream stream,
        int type,
        ulong value)
    {
        var bytes = new List<byte>();
        for (; value > 0; value >>= 8)
            bytes.Insert(0, (byte)value);
        Control(stream, type, bytes.Count);
        stream.Write(bytes.ToArray());
    }

    private static void Control(
        Stream stream,
        int type,
        int size)
    {
        var extended = type > 7;
        var sizeBits = size < 29 ? size : size < 285 ? 29 : 30;
        stream.WriteByte((byte)(((extended ? 0 : type) << 5) | sizeBits));
        if (extended)
            stream.WriteByte((byte)(type - 7));
        if (sizeBits == 29)
            stream.WriteByte((byte)(size - 29));
        else if (sizeBits == 30)
            stream.Write([(byte)((size - 285) >> 8), (byte)(size - 285)]);
    }

    private sealed class Node
    {
        public int Number { get; set; }
        public Node? Left { get; set; }
        public Node? Right { get; set; }
        public int? LeftData { get; set; }
        public int? RightData { get; set; }
    }
}
