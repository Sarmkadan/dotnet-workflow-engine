// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
//
// Tests for WebhookHandler delivery: concurrency, headers, signing and retries
// =============================================================================

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DotNetWorkflowEngine.Integration;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DotNetWorkflowEngine.Tests.Integration;

/// <summary>
/// Contains tests for <see cref="WebhookHandler"/> using a fake HTTP message handler.
/// </summary>
public class WebhookHandlerTests : IDisposable
{
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(15);

    private readonly FakeHttpMessageHandler _handler;
    private readonly HttpClient _httpClient;
    private readonly WebhookHandler _webhookHandler;

    public WebhookHandlerTests()
    {
        _handler = new FakeHttpMessageHandler(HttpStatusCode.OK);
        _httpClient = new HttpClient(_handler);
        _webhookHandler = new WebhookHandler(_httpClient, NullLogger<WebhookHandler>.Instance);
    }

    public void Dispose()
    {
        _httpClient.Dispose();
    }

    [Fact]
    public async Task FireWebhookAsync_FiftyConcurrentEvents_RecordsEveryDelivery()
    {
        var registration = await RegisterAsync();

        await Task.WhenAll(Enumerable.Range(0, 50).Select(i =>
            _webhookHandler.FireWebhookAsync(new WorkflowEvent
            {
                EventType = "workflow.started",
                InstanceId = $"instance-{i}"
            })));

        await WaitForAsync(async () => (await _webhookHandler.GetDeliveryHistoryAsync(registration.Id!, 1000)).Count() == 50);

        var history = (await _webhookHandler.GetDeliveryHistoryAsync(registration.Id!, 1000)).ToList();
        history.Should().HaveCount(50);
        history.Should().OnlyContain(d => d.Success && d.StatusCode == 200);
        _handler.Requests.Should().HaveCount(50);
    }

    [Fact]
    public async Task FireWebhookAsync_CustomAuthorizationHeader_IsSentOnRequest()
    {
        await RegisterAsync(customHeaders: new Dictionary<string, string>
        {
            ["Authorization"] = "Bearer test-token"
        });

        await _webhookHandler.FireWebhookAsync(new WorkflowEvent { EventType = "workflow.started" });
        await WaitForAsync(() => _handler.Requests.Count == 1);

        var request = _handler.Requests.Single();
        request.Headers.Should().ContainKey("Authorization");
        request.Headers["Authorization"].Should().Be("Bearer test-token");
    }

    [Fact]
    public async Task FireWebhookAsync_WithSecret_SignatureHeaderIsHmacSha256OfBody()
    {
        const string secret = "test-signing-secret";
        await RegisterAsync(secret: secret);

        await _webhookHandler.FireWebhookAsync(new WorkflowEvent { EventType = "workflow.started" });
        await WaitForAsync(() => _handler.Requests.Count == 1);

        var request = _handler.Requests.Single();
        var expectedHash = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(request.Body));
        var expectedSignature = "sha256=" + Convert.ToHexString(expectedHash).ToLowerInvariant();

        request.Headers.Should().ContainKey("X-Webhook-Signature");
        request.Headers["X-Webhook-Signature"].Should().Be(expectedSignature);
    }

    [Fact]
    public async Task FireWebhookAsync_ServerError_RetriesUntilAttemptsExhausted()
    {
        _handler.Status = HttpStatusCode.InternalServerError;
        var registration = await RegisterAsync();

        await _webhookHandler.FireWebhookAsync(new WorkflowEvent { EventType = "workflow.started" });
        await WaitForAsync(async () => (await _webhookHandler.GetDeliveryHistoryAsync(registration.Id!)).Count() == 3);

        _handler.Requests.Should().HaveCount(3);
        var attempts = (await _webhookHandler.GetDeliveryHistoryAsync(registration.Id!)).ToList();
        attempts.Should().OnlyContain(d => d.StatusCode == 500 && !d.Success);
        attempts.Select(d => d.AttemptNumber).Should().BeEquivalentTo(new[] { 1, 2, 3 });
    }

    [Fact]
    public async Task FireWebhookAsync_ClientError_IsNotRetried()
    {
        _handler.Status = HttpStatusCode.BadRequest;
        var registration = await RegisterAsync();

        await _webhookHandler.FireWebhookAsync(new WorkflowEvent { EventType = "workflow.started" });
        await WaitForAsync(async () => (await _webhookHandler.GetDeliveryHistoryAsync(registration.Id!)).Any());

        // The first retry would happen after 1s; wait past that to confirm no second request is sent.
        await Task.Delay(TimeSpan.FromMilliseconds(1500));

        _handler.Requests.Should().HaveCount(1);
        var history = (await _webhookHandler.GetDeliveryHistoryAsync(registration.Id!)).ToList();
        history.Should().ContainSingle();
        history[0].StatusCode.Should().Be(400);
        history[0].Success.Should().BeFalse();
    }

    private async Task<WebhookRegistration> RegisterAsync(
        string? secret = null,
        Dictionary<string, string>? customHeaders = null)
    {
        var registration = new WebhookRegistration
        {
            Id = Guid.NewGuid().ToString(),
            Url = "https://webhooks.test/endpoint",
            Events = new List<string> { "workflow.started" },
            Secret = secret,
            CustomHeaders = customHeaders
        };

        await _webhookHandler.RegisterWebhookAsync(registration);
        return registration;
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        await WaitForAsync(() => Task.FromResult(condition()));
    }

    private static async Task WaitForAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow + WaitTimeout;
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("Condition was not met within the timeout.");

            await Task.Delay(20);
        }
    }

    /// <summary>
    /// Fake handler that records each request it receives and responds with a fixed status code.
    /// </summary>
    private sealed class FakeHttpMessageHandler : HttpMessageHandler
    {
        private readonly ConcurrentQueue<CapturedRequest> _requests = new();

        public FakeHttpMessageHandler(HttpStatusCode status)
        {
            Status = status;
        }

        public HttpStatusCode Status { get; set; }

        public ConcurrentQueue<CapturedRequest> Requests => _requests;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);

            var headers = request.Headers.ToDictionary(
                h => h.Key,
                h => string.Join(",", h.Value),
                StringComparer.OrdinalIgnoreCase);

            _requests.Enqueue(new CapturedRequest(body, headers));
            return new HttpResponseMessage(Status);
        }
    }

    /// <summary>
    /// Request data captured by <see cref="FakeHttpMessageHandler"/>.
    /// </summary>
    private sealed record CapturedRequest(string Body, Dictionary<string, string> Headers);
}
