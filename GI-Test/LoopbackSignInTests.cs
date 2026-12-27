using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using GI_Subtitles.Services.Security;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    /// <summary>
    /// The browser's way back into the app. Any page or program on the PC can call the port: a call without this
    /// sign-in's state must not end the player's sign-in, nor put its own words on the page.
    /// </summary>
    [TestClass]
    public class LoopbackSignInTests
    {
        [TestMethod]
        public async Task ErrorWithAWrongState_KeepsWaiting_AndTheRightCallSignsIn()
        {
            using var listener = new LoopbackAuthListener();
            using var browser = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{listener.Port}") };
            Task<string> signIn = listener.WaitForTokenAsync(TimeSpan.FromSeconds(30), CancellationToken.None);

            foreach (string query in new[] { "error=planted-words", "error=planted-words&state=planted-words", "token=planted-words&state=planted-words" })
            {
                using var refused = await browser.GetAsync("/callback?" + query);
                Assert.AreEqual(HttpStatusCode.BadRequest, refused.StatusCode, query);
                StringAssert.DoesNotMatch(await refused.Content.ReadAsStringAsync(), new("planted-words"), query);
                Assert.IsFalse(signIn.IsCompleted, "still waiting after " + query);
            }

            using var done = await browser.GetAsync($"/callback?token=the-real-one&state={listener.State}");
            Assert.AreEqual(HttpStatusCode.OK, done.StatusCode);
            Assert.AreEqual("the-real-one", await signIn);
        }
    }
}
