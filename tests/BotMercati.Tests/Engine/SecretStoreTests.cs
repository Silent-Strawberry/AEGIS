using BotMercati.Engine.Config;

namespace BotMercati.Tests.Engine;

public class SecretStoreTests
{
    [Fact] public void SetGet_EncryptedAtRest_Last4()
    {
        using var dir = new TempDir();
        var path = dir.File("secrets.bin");
        new SecretStore(path).Set(SecretNames.ExchangeApiKey, "ABCDEFGH12345678");
        var s = new SecretStore(path);
        Assert.Equal(("ABCDEFGH12345678", true, "5678"), (s.Get(SecretNames.ExchangeApiKey), s.IsSet(SecretNames.ExchangeApiKey), s.Last4(SecretNames.ExchangeApiKey)));
        var raw = File.ReadAllBytes(path);
        Assert.Equal(-1, raw.AsSpan().IndexOf("ABCDEFGH12345678"u8));
        Assert.Equal(-1, raw.AsSpan().IndexOf("exchange.apiKey"u8));
        Assert.Contains("ABCDEFGH12345678", s.CurrentValues());
        s.Set(SecretNames.TelegramToken, "abc");
        Assert.Equal("****", s.Last4(SecretNames.TelegramToken));
        s.Remove(SecretNames.ExchangeApiKey);
        Assert.False(new SecretStore(path).IsSet(SecretNames.ExchangeApiKey));
        Assert.Null(s.Last4(SecretNames.ExchangeApiKey));
    }
    [Fact] public void UnreadableFile_StartsEmptyWithWarning()
    {
        using var dir = new TempDir();
        File.WriteAllBytes(dir.File("secrets.bin"), [1, 2, 3, 4, 5]);
        var s = new SecretStore(dir.File("secrets.bin"));
        Assert.Null(s.Get(SecretNames.TelegramToken));
        Assert.Equal("Segreti non leggibili con l'utente Windows attuale: reinserisci chiavi e token.", s.LoadWarning);
    }
}
