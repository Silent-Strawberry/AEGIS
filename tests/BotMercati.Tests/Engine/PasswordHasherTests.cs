using BotMercati.Engine.Config;

namespace BotMercati.Tests.Engine;

public class PasswordHasherTests
{
    [Fact] public void Hash_FormatVerifyAndMalformed()
    {
        var h = PasswordHasher.Hash("Password123!");
        var parts = h.Split('$');
        Assert.Equal(("pbkdf2", "210000", 4), (parts[0], parts[1], parts.Length));
        Assert.Equal((16, 32), (Convert.FromBase64String(parts[2]).Length, Convert.FromBase64String(parts[3]).Length));
        Assert.True(PasswordHasher.Verify("Password123!", h));
        Assert.False(PasswordHasher.Verify("password123!", h));
        Assert.NotEqual(h, PasswordHasher.Hash("Password123!"));                                // random salt
        foreach (var bad in new[] { "", "pbkdf2$abc$AAAA$AAAA", "md5$1$AAAA$AAAA", "pbkdf2$210000$***$AAAA" })
            Assert.False(PasswordHasher.Verify("x", bad));
    }
    [Fact] public void Verify_KnownVector_Pbkdf2Sha256() =>                                     // salt = bytes 0..15
        Assert.True(PasswordHasher.Verify("Password123!", "pbkdf2$210000$AAECAwQFBgcICQoLDA0ODw==$XHbgGSAH9AFeNwN3+l/oKCx9aTEMnCd0DX4LEvoXr/s="));
}
