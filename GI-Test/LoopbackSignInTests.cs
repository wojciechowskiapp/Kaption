using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using GI_Subtitles.Services.Security;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    // Any page can call the local port. An invalid state must neither interrupt sign-in nor inject page text.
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
