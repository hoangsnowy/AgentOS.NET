// #337 — Keycloak made the account and its answer got lost (a timeout, a broken connection, a gateway that gave up). Callers take
// an ordinary exception as "there is no account" and hand the invitation back, so the client may throw one only when that is
// certain. Otherwise it looks: the account is there and it goes on, or nobody knows and it says so.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AgentOs.Modules.Tenants.Keycloak;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Polly.CircuitBreaker;
using Polly.Timeout;
using Shouldly;
using Xunit;

namespace AgentOs.Tests.Identity;

public sealed class KeycloakAdminClientLostAnswerTests : IDisposable
{
    private readonly FakeKeycloak _keycloak = new();
    private readonly HttpClient _http;
    private readonly KeycloakAdminClient _client;

    public KeycloakAdminClientLostAnswerTests()
    {
        _http = new HttpClient(_keycloak) { BaseAddress = new Uri("http://kc/") };
        _client = new KeycloakAdminClient(_http, Options.Create(new KeycloakAdminOptions { BaseUrl = "http://kc", Realm = "agentic" }),
            NullLogger<KeycloakAdminClient>.Instance) { SecondLook = TimeSpan.FromMilliseconds(20) };
    }

    public void Dispose()
    {
        _client.Dispose();
        _http.Dispose();
        _keycloak.Dispose();
    }

    public static TheoryData<string> Lost => ["resilience timeout", "client timeout", "connection broke", "bad gateway", "gateway timeout", "request timeout", "created without address"];

    // A proxy also says 503, or 500, when the connection broke after it had passed the request on.
    [Theory]
    [MemberData(nameof(Lost))]
    [InlineData("server error")]
    [InlineData("unavailable")]
    public async Task CreateUserAsync_AnswerLost_AccountIsThere_GoesOnWithIt(string how)
    {
        _keycloak.OnCreate = () => { _keycloak.Add("u-bob"); return Lose(how); };

        (await CreateAsync()).ShouldBe("u-bob");

        _keycloak.Creates.ShouldBe(1);
        _keycloak.Granted.ShouldBe(["u-bob"]);
    }

    // It arrives while the first look is over already.
    [Fact]
    public async Task CreateUserAsync_AnswerLost_AccountAppearsLate_IsFoundByTheSecondLook()
    {
        _keycloak.OnCreate = () => Lose("resilience timeout");
        _keycloak.OnLook = look => { if (look == 2) { _keycloak.Add("u-bob"); } };

        (await CreateAsync()).ShouldBe("u-bob");
    }

    [Theory]
    [MemberData(nameof(Lost))]
    public async Task CreateUserAsync_AnswerLost_NoAccountToBeSeen_SaysThatItMayExist(string how)
    {
        _keycloak.OnCreate = () => Lose(how);

        var error = await Should.ThrowAsync<KeycloakUserLeftBehindException>(CreateAsync);

        error.UserId.ShouldBeNull();
        error.Message.ShouldContain("'bob'");
        _keycloak.Looks.ShouldBe(2);
        _keycloak.Creates.ShouldBe(1);
    }

    [Fact]
    public async Task CreateUserAsync_AnswerLost_AndTheLookFailsToo_SaysThatItMayExist()
    {
        _keycloak.OnCreate = () => { _keycloak.Add("u-bob"); return Lose("resilience timeout"); };
        _keycloak.OnLook = _ => throw new BrokenCircuitException();

        (await Should.ThrowAsync<KeycloakUserLeftBehindException>(CreateAsync)).UserId.ShouldBeNull();
    }

    // A real outage must not use invitations up: Keycloak says 503, and that there is no such account.
    [Theory]
    [InlineData("server error")]
    [InlineData("unavailable")]
    public async Task CreateUserAsync_KeycloakFailed_AndThereIsNoAccount_IsARefusal(string how)
    {
        _keycloak.OnCreate = () => Lose(how);

        await Should.ThrowAsync<KeycloakAdminException>(CreateAsync);

        _keycloak.Looks.ShouldBe(1);
    }

    // The person tried again with the same values, and that call made the account. Going on with it here would give it this
    // call's roles, or delete it when this call fails later on.
    [Theory]
    [InlineData("resilience timeout")]
    [InlineData("unavailable")]
    public async Task CreateUserAsync_AnswerLost_AnotherCallsAccountWithTheSameValues_IsNotTaken(string how)
    {
        _keycloak.Add("u-else", mark: "another-call");
        _keycloak.OnCreate = () => Lose(how);

        (await Should.ThrowAsync<KeycloakUserLeftBehindException>(CreateAsync)).UserId.ShouldBeNull();

        _keycloak.Granted.ShouldBeEmpty();
        _keycloak.Deleted.ShouldBeEmpty();
    }

    // Here it is certain that no account was made, so the caller may try again.
    [Fact]
    public async Task CreateUserAsync_NeverReachedKeycloakOrRefused_ThrowsTheCauseItself_WithoutLooking()
    {
        _keycloak.OnCreate = () => throw new BrokenCircuitException();
        await Should.ThrowAsync<BrokenCircuitException>(CreateAsync);

        _keycloak.OnCreate = () => throw new HttpRequestException(HttpRequestError.ConnectionError, "refused");
        await Should.ThrowAsync<HttpRequestException>(CreateAsync);

        _keycloak.OnCreate = () => new HttpResponseMessage(HttpStatusCode.Conflict) { Content = new StringContent("User exists with same username") };
        (await Should.ThrowAsync<KeycloakAdminException>(CreateAsync)).StatusCode.ShouldBe(HttpStatusCode.Conflict);

        _keycloak.Looks.ShouldBe(0);
    }

    // The set-up of the new account failed, and deleting it ran into the resilience handler's own timeout.
    [Fact]
    public async Task CreateUserAsync_DeletingTheHalfMadeAccountTimesOut_NamesIt()
    {
        _keycloak.OnCreate = () => { _keycloak.Add("u-bob"); return FakeKeycloak.Created("u-bob"); };
        _keycloak.OnGrant = () => new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("boom") };
        _keycloak.OnDelete = () => throw new TimeoutRejectedException();

        (await Should.ThrowAsync<KeycloakUserLeftBehindException>(CreateAsync)).UserId.ShouldBe("u-bob");
    }

    private Task<string> CreateAsync() => _client.CreateUserAsync("bob", "bob@acme.test", "acme", ["member"], sendVerifyEmail: false, "Sup3rSecure!Pass");

    private static HttpResponseMessage Lose(string how) => how switch
    {
        "server error" => new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("") },
        "unavailable" => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("upstream connect error") },
        "request timeout" => new HttpResponseMessage(HttpStatusCode.RequestTimeout) { Content = new StringContent("") },
        "resilience timeout" => throw new TimeoutRejectedException(),
        "client timeout" => throw new TaskCanceledException("timeout"),
        "connection broke" => throw new HttpRequestException(HttpRequestError.ResponseEnded, "ended"),
        "bad gateway" => new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("") },
        "gateway timeout" => new HttpResponseMessage(HttpStatusCode.GatewayTimeout) { Content = new StringContent("") },
        _ => new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("") },
    };

    // Just enough of Keycloak's admin API to hold accounts.
    private sealed class FakeKeycloak : HttpMessageHandler
    {
        private readonly List<object> _users = [];
        private string _mark = string.Empty;
        private readonly List<HttpResponseMessage> _owned = [];

        public Func<HttpResponseMessage> OnCreate { get; set; } = () => Created("u-new");

        public Action<int> OnLook { get; set; } = _ => { };

        public Func<HttpResponseMessage> OnGrant { get; set; } = () => new HttpResponseMessage(HttpStatusCode.NoContent);

        public Func<HttpResponseMessage> OnDelete { get; set; } = () => new HttpResponseMessage(HttpStatusCode.NoContent);

        public int Creates { get; private set; }

        public int Looks { get; private set; }

        public List<string> Granted { get; } = [];

        public List<string> Deleted { get; } = [];

        public static HttpResponseMessage Created(string id)
            => new(HttpStatusCode.Created) { Headers = { Location = new Uri($"http://kc/admin/realms/agentic/users/{id}") } };

        // The mark of the create request at hand, unless another is given.
        public void Add(string id, string? mark = null)
            => _users.Add(new
            {
                id,
                username = "bob",
                email = "bob@acme.test",
                attributes = new Dictionary<string, string[]> { ["tenant"] = ["acme"], ["agentos_creation"] = [mark ?? _mark] },
            });

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var id = path.Split('/').SkipWhile(p => p != "users").Skip(1).FirstOrDefault() ?? string.Empty;
            if (path.EndsWith("/token", StringComparison.Ordinal)) { return Json(new { access_token = "tok", expires_in = 300 }); }
            if (path.Contains("/roles/", StringComparison.Ordinal)) { return Json(new { id = "role-member", name = "member" }); }
            if (request.Method == HttpMethod.Delete)
            {
                Deleted.Add(id);
                return OnDelete();
            }
            if (path.EndsWith("/role-mappings/realm", StringComparison.Ordinal))
            {
                Granted.Add(id);
                return OnGrant();
            }
            if (request.Method == HttpMethod.Get)
            {
                OnLook(++Looks);
                return Json(_users);
            }
            Creates++;
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            _mark = body.RootElement.GetProperty("attributes").GetProperty("agentos_creation")[0].GetString()!;
            return OnCreate();
        }

        private HttpResponseMessage Json(object body)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
            _owned.Add(response);
            return response;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { _owned.ForEach(r => r.Dispose()); }
            base.Dispose(disposing);
        }
    }
}
