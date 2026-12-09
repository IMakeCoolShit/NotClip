using NotClip.Core;
using Xunit;

namespace NotClip.Tests;

public class ScreenOrderTests
{
    [Theory]
    [InlineData("Plain English line for testing", "Plain English line for testing")]
    [InlineData("مرحبا بالعالم هذا سطر عربي", "عربي سطر هذا بالعالم مرحبا")]
    [InlineData("موعد Design Review يوم الخميس عبر Zoom", "Zoom عبر الخميس يوم Design Review موعد")]
    [InlineData("Meeting with أحمد at 3pm today", "Meeting with أحمد at 3pm today")]
    [InlineData("میٹنگ Zoom پر کل ہوگی", "ہوگی کل پر Zoom میٹنگ")]
    [InlineData("جلسه با Sara در تهران", "تهران در Sara با جلسه")]
    [InlineData("פגישה עם David ביום חמישי", "חמישי ביום David עם פגישה")]
    [InlineData("Visit the Arabic docs for more", "Visit the Arabic docs for more")]
    [InlineData("جلسه فردا ساعت ۱۰ صبح در Zoom است", "است Zoom در صبح ۱۰ ساعت فردا جلسه")]
    [InlineData("Check the release notes — فيها كل التفاصيل", "Check the release notes — التفاصيل كل فيها")]
    [InlineData("שלום @Ahmed, הקובץ נמצא ב-docs/readme.md", "ב-docs/readme.md נמצא הקובץ @Ahmed, שלום")]
    [InlineData("مرحبا Sara@ هل رأيت التحديث الجديد؟", "الجديد؟ التحديث رأيت هل @Sara مرحبا")]
    [InlineData("שלום Ahmed@, הקובץ נמצא ב-docs/readme.md", "ב-docs/readme.md נמצא הקובץ @Ahmed, שלום")]
    [InlineData("Sara@", "@Sara")]
    [InlineData("mail me at  someone@example.com", "mail me at  someone@example.com")]
    [InlineData("‏Design يوم الخميس", "الخميس يوم Design")]
    public void OfLine_WordsLeftToRightAsDrawn(string typed, string onScreen) => Assert.Equal(onScreen, ScreenOrder.OfLine(typed));
}
