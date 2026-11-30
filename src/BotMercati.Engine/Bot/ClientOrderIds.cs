using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using BotMercati.Core.Model;

namespace BotMercati.Engine.Bot;

/// <summary>
/// Deterministic client order ids (spec 18.1): a UUID built from the first 16 bytes of
/// SHA-256("{exchangeId}|{symbol}|{purpose}|{yyyy-MM-dd}|{sequence}") with the version-4/variant bits set,
/// so strict validators (Bitvavo) accept it. <c>CcxtClientIds</c> adapts it per exchange (OKX drops the dashes).
/// </summary>
public static class ClientOrderIds
{
    public static string For(string exchangeId, string symbol, OrderPurpose purpose, DateOnly signalDay, int sequence)
    {
        var input = string.Create(CultureInfo.InvariantCulture, $"{exchangeId}|{symbol}|{purpose}|{signalDay:yyyy-MM-dd}|{sequence}");
        var b = SHA256.HashData(Encoding.UTF8.GetBytes(input)).AsSpan(0, 16).ToArray();
        b[6] = (byte)((b[6] & 0x0F) | 0x40);
        b[8] = (byte)((b[8] & 0x3F) | 0x80);
        var hex = Convert.ToHexString(b).ToLowerInvariant();
        return $"{hex[..8]}-{hex[8..12]}-{hex[12..16]}-{hex[16..20]}-{hex[20..]}";
    }
}
