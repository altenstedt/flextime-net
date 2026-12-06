using Flextime.Daemon;

namespace Test.Flextime;

public class RouterMakersTests
{
    [Theory]
    [InlineData("d0:21:f9:12:34:56", "Ubiquiti")]
    [InlineData("00:03:93:12:34:56", "Apple, often a phone's hotspot that travels with you")]
    [InlineData("94:83:c4:12:34:56", "GL.iNet, a travel router that goes where you go")]
    [InlineData("40:40:6b:12:34:56", "Icomera, Wi-Fi on board a train, bus or plane")]
    [InlineData("00:13:f2:12:34:56", "Klas, Wi-Fi on board a train, bus or plane")]
    [InlineData("00:06:cf:12:34:56", "Thales, Wi-Fi on board a train, bus or plane")]
    [InlineData("00:1c:42:12:34:56", "Parallels, a virtual machine's network")]
    [InlineData("08:00:27:12:34:56", "VirtualBox, a virtual machine's network")]
    [InlineData("52:54:00:12:34:56", "QEMU, a virtual machine's network")]
    [InlineData("00:15:5d:12:34:56", "Hyper-V, a virtual machine's network")]
    [InlineData("da:21:f9:12:34:56", "Unknown, U/L bit 1 (locally administered)")]
    [InlineData("6e:63:f8:12:34:56", "Ubiquiti, with U/L bit 1 (locally administered) read as 0")]
    [InlineData("d2:21:f9:12:34:56", "Ubiquiti, with U/L bit 1 (locally administered) read as 0")]
    [InlineData("02:03:93:12:34:56", "Unknown, U/L bit 1 (locally administered)")]
    [InlineData("6d:63:f8:12:34:56", "Unknown, I/G bit 1 (group address)")]
    [InlineData("01:00:5e:12:34:56", "Unknown, I/G bit 1 (group address)")]
    [InlineData("00:00:00:12:34:56", "Unknown")]
    [InlineData("70:66:b9:12:34:56", "Huawei, often a phone's hotspot that travels with you")]
    [InlineData("e0:06:30:12:34:56", "Huawei")]
    [InlineData("cc:03:fa:12:34:56", "Vantiva")]
    [InlineData("34:e3:80:12:34:56", "Genexis")]
    [InlineData("00:26:12:12:34:56", "Starlink")]
    public void Describe(string mac, string expected)
    {
        Assert.Equal(expected, RouterMakers.Describe(mac));
    }

    [Fact]
    public void Describe_without_an_address_is_null()
    {
        Assert.Null(RouterMakers.Describe(null));
        Assert.Null(new Router("192.168.4.1", "en0", null).MakerLine);
    }

    [Fact]
    public void The_maker_line_names_the_maker()
    {
        var router = new Router("172.20.12.1", "en0", null, "d0:21:f9:12:34:56");

        Assert.Equal("Router maker    :  Ubiquiti", router.MakerLine);
        Assert.Equal("Ubiquiti", router.Maker);
        Assert.False(router.RandomAddress);
    }

    [Fact]
    public void A_random_address_has_no_maker()
    {
        var router = new Router("172.20.10.1", "en0", null, "da:21:f9:12:34:56");

        Assert.Null(router.Maker);
        Assert.True(router.RandomAddress);
    }

    [Fact]
    public void A_derived_address_names_the_network_maker()
    {
        var router = new Router("192.168.1.1", "en0", null, "6e:63:f8:12:34:56");

        Assert.Equal("Ubiquiti", router.Maker);
        Assert.False(router.RandomAddress);
    }

    [Fact]
    public void A_derived_address_never_names_a_phone_maker()
    {
        Assert.Null(RouterMakers.FindDerived("02:03:93:12:34:56"));
        Assert.Null(new Router("172.20.10.1", "en0", null, "02:03:93:12:34:56").Maker);
    }

    [Fact]
    public void The_location_help_key_fits_in_80_columns()
    {
        Assert.All(LocationHelp.Key.Split('\n'), line => Assert.True(line.Length <= 80, line));
        Assert.All(PauseHelp.Key.Split('\n'), line => Assert.True(line.Length <= 80, line));
    }
}
