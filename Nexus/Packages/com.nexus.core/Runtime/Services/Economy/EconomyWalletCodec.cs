using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Nexus.Core.Services
{
    // One versioned payload per currency: promotion must not split receipt identity
    // from its balance. Legacy numeric keys are read only until this key exists.
    internal static class EconomyWalletCodec
    {
        private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);
        internal const string KeyPrefix = "NT_EcoWallet_";
        internal static string Key(string currencyId) => KeyPrefix + currencyId;
        internal static void ValidateReceiptId(string receiptId) => StrictUtf8.GetByteCount(receiptId);

        internal static string Encode(long balance, BigDouble bigBalance, bool isBig, HashSet<string> receipts)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream, StrictUtf8, leaveOpen: true);
            writer.Write((byte)1);
            writer.Write(isBig);
            if (isBig)
            {
                writer.Write(bigBalance.Mantissa);
                writer.Write(bigBalance.Exponent);
            }
            else writer.Write(balance);
            writer.Write(receipts.Count);
            foreach (string receipt in receipts) writer.Write(receipt);
            writer.Flush();
            return Convert.ToBase64String(stream.ToArray());
        }

        // The receipt set only grows, so the same set object with the same count has the same content: the cache needs no
        // invalidation. The part of the payload after the last whole 3-byte group of the header is encoded once; the rest of the
        // header (balance) is encoded per write. Base64 of the concatenation equals Encode's output (#450).
        internal sealed class ReceiptTail
        {
            internal HashSet<string> Set;
            internal int Count;
            internal bool IsBig;
            internal string Base64;
        }

        internal static string Encode(long balance, BigDouble bigBalance, bool isBig, HashSet<string> receipts, ref ReceiptTail tail)
        {
            // version + mode + balance (8, or 16 when big) + count (4)
            int headerLength = isBig ? 22 : 14;
            int aligned = headerLength / 3 * 3;
            if (tail == null || !ReferenceEquals(tail.Set, receipts) || tail.Count != receipts.Count || tail.IsBig != isBig)
            {
                var tailBytes = Convert.FromBase64String(Encode(0, default, isBig, receipts));
                tail = new ReceiptTail
                {
                    Set = receipts, Count = receipts.Count, IsBig = isBig,
                    Base64 = Convert.ToBase64String(tailBytes, aligned, tailBytes.Length - aligned)
                };
            }
            var header = new byte[headerLength];
            header[0] = 1;
            header[1] = isBig ? (byte)1 : (byte)0;
            if (isBig)
            {
                BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(2), BitConverter.DoubleToInt64Bits(bigBalance.Mantissa));
                BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(10), bigBalance.Exponent);
            }
            else BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(2), balance);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(headerLength - 4), receipts.Count);
            return Convert.ToBase64String(header, 0, aligned) + tail.Base64;
        }

        internal static bool TryDecode(string value, out long balance, out BigDouble bigBalance,
            out bool isBig, out HashSet<string> receipts)
        {
            balance = 0;
            bigBalance = default;
            isBig = false;
            receipts = null;
            if (string.IsNullOrEmpty(value)) return false;
            try
            {
                using var stream = new MemoryStream(Convert.FromBase64String(value), writable: false);
                using var reader = new BinaryReader(stream, StrictUtf8);
                if (reader.ReadByte() != 1) return false;
                byte mode = reader.ReadByte();
                if (mode > 1) return false;
                isBig = mode == 1;
                if (isBig)
                {
                    double mantissa = reader.ReadDouble();
                    long exponent = reader.ReadInt64();
                    if (double.IsNaN(mantissa) || double.IsInfinity(mantissa) || mantissa < 0) return false;
                    bigBalance = new BigDouble(mantissa, exponent);
                }
                else
                {
                    balance = reader.ReadInt64();
                    if (balance < 0) return false;
                }
                int count = reader.ReadInt32();
                if (count < 1 || count > stream.Length - stream.Position) return false;
                var ids = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < count; i++)
                {
                    string id = reader.ReadString();
                    if (string.IsNullOrWhiteSpace(id) || !ids.Add(id)) return false;
                }
                if (stream.Position != stream.Length) return false;
                receipts = ids;
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is FormatException || ex is ArgumentException)
            {
                return false;
            }
        }
    }
}
