using System.Net;
using System.Text;
using System.Text.Json;
using SlotifyBantay.Core.Telegram;

namespace SlotifyBantay.Core.Tests.Telegram;

public sealed class TelegramClientTests
{
    private const string Token = "123456789:AAH-secret-token-value";

    [Fact]
    public async Task GetMe_parses_bot_username_and_calls_correct_url()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK,
            """{"ok":true,"result":{"id":42,"is_bot":true,"first_name":"Shop","username":"MyShopBantayBot"}}"""));
        var client = new TelegramClient(new HttpClient(handler), Token);

        var me = await client.GetMeAsync();

        Assert.Equal(42, me.Id);
        Assert.Equal("MyShopBantayBot", me.Username);
        Assert.Equal($"https://api.telegram.org/bot{Token}/getMe", handler.Requests[0].Uri);
    }

    [Fact]
    public async Task GetUpdates_sends_offset_and_timeout_and_parses_messages()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """
            {"ok":true,"result":[
              {"update_id":1001,"message":{"message_id":5,"from":{"id":7,"first_name":"Rain"},
                "chat":{"id":7,"type":"private","first_name":"Rain"},"date":1,"text":"/pair 123456"}},
              {"update_id":1002,"message":{"message_id":6,"from":{"id":8,"first_name":"Co"},
                "chat":{"id":-100555,"type":"group","title":"Shop Group"},"date":1,"text":"/status@MyShopBantayBot"}},
              {"update_id":1003,"message":{"message_id":7,"chat":{"id":7,"type":"private"},"date":1,"sticker":{}}},
              {"update_id":1004,"edited_message":{"message_id":5,"chat":{"id":7,"type":"private"},"date":1,"text":"x"}}
            ]}
            """));
        var client = new TelegramClient(new HttpClient(handler), Token);

        var updates = await client.GetUpdatesAsync(offset: 1001, timeoutSec: 50);

        var body = JsonDocument.Parse(handler.Requests[0].Body!).RootElement;
        Assert.Equal(1001, body.GetProperty("offset").GetInt64());
        Assert.Equal(50, body.GetProperty("timeout").GetInt32());
        Assert.EndsWith("/getUpdates", handler.Requests[0].Uri);

        Assert.Equal(new long[] { 1001, 1002, 1003, 1004 }, updates.Select(u => u.UpdateId));
        Assert.Equal(7, updates[0].ChatId);
        Assert.Equal("private", updates[0].ChatType);
        Assert.Equal("Rain", updates[0].ChatLabel);
        Assert.Equal("/pair 123456", updates[0].Text);
        Assert.Equal(-100555, updates[1].ChatId);
        Assert.Equal("Shop Group", updates[1].ChatLabel);
        Assert.Null(updates[2].Text);   // non-text message
        Assert.Null(updates[3].ChatId); // edited messages are ignored, but the id still advances the offset
    }

    [Fact]
    public async Task SendMessage_posts_plain_text_without_parse_mode()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """{"ok":true,"result":{"message_id":9}}"""));
        var client = new TelegramClient(new HttpClient(handler), Token);

        await client.SendMessageAsync(7, "PC_01 *bold?* ₱5");

        var body = JsonDocument.Parse(handler.Requests[0].Body!).RootElement;
        Assert.Equal(7, body.GetProperty("chat_id").GetInt64());
        Assert.Equal("PC_01 *bold?* ₱5", body.GetProperty("text").GetString());
        Assert.False(body.TryGetProperty("parse_mode", out _));
    }

    [Fact]
    public async Task Api_error_becomes_typed_exception_with_retry_after()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.TooManyRequests,
            """{"ok":false,"error_code":429,"description":"Too Many Requests: retry after 7","parameters":{"retry_after":7}}"""));
        var client = new TelegramClient(new HttpClient(handler), Token);

        var ex = await Assert.ThrowsAsync<TelegramApiException>(() => client.SendMessageAsync(7, "hi"));

        Assert.Equal(429, ex.ErrorCode);
        Assert.Equal(TimeSpan.FromSeconds(7), ex.RetryAfter);
        Assert.False(ex.IsPermanentForChat);
    }

    [Fact]
    public async Task Blocked_by_user_is_permanent_for_that_chat()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.Forbidden,
            """{"ok":false,"error_code":403,"description":"Forbidden: bot was blocked by the user"}"""));
        var client = new TelegramClient(new HttpClient(handler), Token);

        var ex = await Assert.ThrowsAsync<TelegramApiException>(() => client.SendMessageAsync(7, "hi"));

        Assert.True(ex.IsPermanentForChat);
        Assert.False(ex.IsUnauthorized);
    }

    [Fact]
    public async Task Group_upgraded_to_supergroup_is_permanent_for_the_old_chat_id()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.BadRequest,
            """{"ok":false,"error_code":400,"description":"Bad Request: group chat was upgraded to a supergroup chat","parameters":{"migrate_to_chat_id":-1001234}}"""));
        var client = new TelegramClient(new HttpClient(handler), Token);

        var ex = await Assert.ThrowsAsync<TelegramApiException>(() => client.SendMessageAsync(-555, "hi"));

        Assert.True(ex.IsPermanentForChat);
        Assert.Equal(-1001234, ex.MigrateToChatId);
    }

    [Fact]
    public async Task GetUpdates_reports_group_migration_service_messages()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """
            {"ok":true,"result":[
              {"update_id":2001,"message":{"message_id":9,"chat":{"id":-555,"type":"group","title":"Shop"},"date":1,"migrate_to_chat_id":-1001234}}
            ]}
            """));
        var client = new TelegramClient(new HttpClient(handler), Token);

        var u = Assert.Single(await client.GetUpdatesAsync(0, 1));

        Assert.Equal(-555, u.ChatId);
        Assert.Equal(-1001234, u.MigrateToChatId);
        Assert.Null(u.Text);
    }

    [Fact]
    public async Task Bad_token_is_unauthorized()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.Unauthorized,
            """{"ok":false,"error_code":401,"description":"Unauthorized"}"""));
        var client = new TelegramClient(new HttpClient(handler), Token);

        var ex = await Assert.ThrowsAsync<TelegramApiException>(() => client.GetMeAsync());

        Assert.True(ex.IsUnauthorized);
    }

    [Fact]
    public async Task Network_failure_message_never_contains_the_token()
    {
        var handler = new StubHandler(req =>
            throw new HttpRequestException($"Connection failed for {req.RequestUri}"));
        var client = new TelegramClient(new HttpClient(handler), Token);

        var ex = await Assert.ThrowsAsync<TelegramNetworkException>(() => client.SendMessageAsync(7, "hi"));

        Assert.DoesNotContain(Token, ex.ToString());
        Assert.Contains("bot***", ex.Message);
    }

    [Fact]
    public async Task Non_json_gateway_error_is_a_network_problem_not_a_crash()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.BadGateway)
        {
            Content = new StringContent("<html>502 Bad Gateway</html>", Encoding.UTF8, "text/html"),
        });
        var client = new TelegramClient(new HttpClient(handler), Token);

        var ex = await Assert.ThrowsAsync<TelegramNetworkException>(() => client.GetMeAsync());
        Assert.Contains("502", ex.Message);
    }

    private static HttpResponseMessage Json(HttpStatusCode code, string json) =>
        new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(string Uri, string? Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            Requests.Add((request.RequestUri!.ToString(), body));
            return respond(request);
        }
    }
}
