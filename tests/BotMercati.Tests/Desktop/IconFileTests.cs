using BotMercati.Desktop;
using BotMercati.Core.Time;
using BotMercati.Tests.Engine;
using System.Net;

namespace BotMercati.Tests.Desktop;

public class IconFileTests
{
    [Fact] public void Ico_HasSizes16_32_48_256_At32bpp_256IsPng()
    {
        var b = File.ReadAllBytes(RepoFiles.Path("src", "BotMercati.Desktop", "botmercati.ico"));
        Assert.Equal((0, 1, 4), ((int)BitConverter.ToUInt16(b, 0), (int)BitConverter.ToUInt16(b, 2), (int)BitConverter.ToUInt16(b, 4)));
        Assert.Equal(new[] { 16, 32, 48, 256 }, Enumerable.Range(0, 4).Select(i => b[6 + 16 * i] == 0 ? 256 : b[6 + 16 * i]));
        Assert.All(Enumerable.Range(0, 4), i => Assert.Equal(32, (int)BitConverter.ToUInt16(b, 6 + 16 * i + 6)));
        var png = BitConverter.ToInt32(b, 6 + 16 * 3 + 12);
        Assert.Equal(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G' }, b[png..(png + 4)]);
    }
}
