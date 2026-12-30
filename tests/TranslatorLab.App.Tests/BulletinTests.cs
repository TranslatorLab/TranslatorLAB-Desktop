using TranslatorLab.App;
using System.Text;
using System.Security.Cryptography;

namespace TranslatorLab.App.Tests;

public class BulletinTests
{
    // Public, signed service launch notice. No release secrets are needed to run these tests.
    const string Json="""{"Payload":"eyJDaGFubmVsIjoiVHJhbnNsYXRvckxBQi9zdGFibGUvdjEiLCJTZXJpYWwiOjE3OTc0NTAyNjcsIkV4cGlyZXMiOjE4MDUyMjYyNjcsIkxhdGVzdCI6IjEuNC44MCIsIk5vdGVzIjoiVHJhbnNsYXRvckxBQiDmm7TmlrDlhazlkYrmnI3liqHlt7LkuIrnur/jgIJcblxu5LuK5ZCO5omT5byA57+76K+R5Zmo5pe277yM5L2g5Lya5pS25Yiw5paw55qE5pu05paw6K+05piO44CCXG7lnKjjgIzluK7liqkg4oaSIOajgOafpeabtOaWsOOAjeS4reWPr+S7peWbnueci+acgOi/keS4gOadoeWFrOWRiuOAglxu5pyJ6YCC5ZCI5b2T5YmN54mI5pys55qE6KGl5LiB5pe277yM5LiL6L295YmN5Lya5pi+56S65aSn5bCP77yM55Sx5L2g5Yaz5a6a5piv5ZCm5a6J6KOF44CCXG5cbuacrOasoeS7heWPkeW4g+WFrOWRiu+8jOaXoOmcgOS4i+i9veaWh+S7tuOAgiIsIk9mZmVycyI6e319","Signature":"MEUCIBjfSq7i8kbSwqdDtb2wosoGT2ETxLISaJRktYQGJDyAAiEAgelhBw/6UdS8R7W7vFN2ZuVxKUgrEmM1ESSpVMOK5+Y="}""";
    const long Stamp=1797450267;
    [Fact]
    public void RejectsFormerReleaseKeyEvenForAnAuthenticOldBulletin()
        =>Assert.Throws<CryptographicException>(()=>ReleaseBulletin.Parse(Encoding.UTF8.GetBytes(Json),Stamp+1,Stamp));

    private static ReleaseBulletin Notice() => new("TranslatorLAB/stable/v1",Stamp,Stamp+7776000,
        "1.4.170","Manual installation",new());

    [Fact]
    public void AcceptsNoticeWithoutPatch()
    {
        var notice=ReleaseBulletin.Validate(Notice(),Stamp+1,Stamp);
        Assert.Empty(notice.Offers);
        Assert.Equal("1.4.170",notice.Latest);
    }
    [Theory]
    [InlineData(0,1)]
    [InlineData(7776000,0)]
    [InlineData(-601,0)]
    public void RejectsStaleOrFutureAnnouncement(long elapsed,long ahead)
        =>Assert.Throws<InvalidDataException>(()=>ReleaseBulletin.Validate(Notice(),Stamp+elapsed,Stamp+ahead));

    [Fact]
    public void RejectsChangedBody()
    {
        var json=Encoding.UTF8.GetBytes(Json);
        json[16]=json[16]==65?(byte)66:(byte)65;
        Assert.Throws<CryptographicException>(()=>ReleaseBulletin.Parse(json,Stamp,0));
    }
}
