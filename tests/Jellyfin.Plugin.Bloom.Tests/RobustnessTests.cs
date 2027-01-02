using System.Buffers.Text;
using System.Net;
using System.Text;
using Jellyfin.Plugin.Bloom.Crypto;
using Jellyfin.Plugin.Bloom.Models;
using Jellyfin.Plugin.Bloom.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Bloom.Tests;

public class RobustnessTests
{
    [Theory]
    [InlineData("{\"code\":404,\"message\":\"Not Found\"}")]
    [InlineData("{\"error\":{\"message\":\"nope\"}}")]
    [InlineData("{\"code\":[1],\"error\":true}")]
    [InlineData("[\"not an object\"]")]
    [InlineData("<html>Bad gateway</html>")]
    public void ErrorsFromOtherServersNeverThrow(string body)
    {
        Text.UseRequestLanguage("en");
        Assert.Equal("HTTP 404", PeerClient.DescribeError(HttpStatusCode.NotFound, Encoding.UTF8.GetBytes(body)));
    }

    [Fact]
    public void AFriendCanOnlyPickTextsThatNeedNoValues()
    {
        Text.UseRequestLanguage("en");

        // A known code is shown in our language.
        Assert.Equal("HTTP 403: Invalid key.", PeerClient.DescribeError(HttpStatusCode.Forbidden, Encoding.UTF8.GetBytes("{\"code\":\"InvalidKey\",\"error\":\"Clé invalide.\"}")));

        // A text with placeholders would need values the friend does not send: its own message is shown instead.
        Assert.Equal(
            "HTTP 403: boom",
            PeerClient.DescribeError(HttpStatusCode.Forbidden, Encoding.UTF8.GetBytes("{\"code\":\"HttpErrorWithMessage\",\"error\":\"boom\"}")));
    }

    [Theory]
    [InlineData(true, true, "The answer isn't signed with this server's key (wrong URL, a proxy altering answers, or impersonation).")]
    [InlineData(true, false, "Unreadable answer.")]
    [InlineData(false, false, "The answer isn't signed with this server's key (wrong URL, a proxy altering answers, or impersonation).")]
    public async Task AnAnswerCutOnItsWayIsRefusedButNotCalledForged(bool signed, bool whole, string error)
    {
        Text.UseRequestLanguage("en");
        using var alice = ServerIdentity.CreateEphemeral();
        using var bob = ServerIdentity.CreateEphemeral();
        const string Sent = "{\"libraryId\":\"films\",\"items\":[{\"id\":\"1\",\"name\":\"Movie\"}]}";
        var received = whole ? Sent.Replace("Movie", "Other", StringComparison.Ordinal) : Sent[..^20];
        var client = new PeerClient(
            new Friend(request =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(received) };
                if (signed)
                {
                    var nonce = request.Headers.GetValues(FedProtocol.HeaderNonce).Single();
                    response.Headers.Add(FedProtocol.HeaderSignature, Base64Url.EncodeToString(alice.Sign(FedProtocol.ResponseSigningInput(alice.ServerId, nonce, 200, Encoding.UTF8.GetBytes(Sent)))));
                }

                return response;
            }),
            bob,
            NullLogger<PeerClient>.Instance);

        var refused = await Assert.ThrowsAsync<PeerRequestException>(() => client.SendJsonAsync<CatalogPage>(
            new PeerEndpoint(alice.ServerId, "https://alice.example", alice.PublicKey), HttpMethod.Get, "/Bloom/Peer/Catalog", null, CancellationToken.None));

        Assert.Equal(error, refused.Message);
    }

    [Fact]
    public void NfoTextKeepsEmojiButDropsWhatXmlCannotHold()
    {
        Assert.Equal("Coco 🎸 2017", NfoBuilder.Clean("Coco 🎸 2017"));
        Assert.Equal("ab", NfoBuilder.Clean("a\u0001b"));
        Assert.Equal("ab", NfoBuilder.Clean("a\ud83cb"));
        Assert.Equal("a", NfoBuilder.Clean("a\ud83c"));
        Assert.Equal("ab", NfoBuilder.Clean("a\udfb8b"));
    }

    private sealed class Friend(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(answer(request));
    }
}
