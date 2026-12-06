// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// ===================================================================

using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading.Tasks;
using DotNetWorkflowEngine.Exceptions;

namespace DotNetWorkflowEngine.Integration;

/// <summary>
/// Named constants used by the HTTP client factory and retry helpers.
/// </summary>
internal static class HttpClientConstants
{
    /// <summary>Name of the client returned when no name is specified.</summary>
    public const string DefaultClientName = "default";

    /// <summary>Default request timeout in seconds.</summary>
    public const int DefaultTimeoutSeconds = 30;

    /// <summary>Default maximum number of attempts for retried requests.</summary>
    public const int DefaultMaxRetries = 3;

    /// <summary>Default delay in milliseconds before the first retry.</summary>
    public const int DefaultRetryDelayMs = 1000;

    /// <summary>Base of the exponential backoff: delay doubles on each attempt.</summary>
    public const int BackoffBase = 2;

    /// <summary>Lowest HTTP status code treated as a client error (inclusive).</summary>
    public const int ClientErrorRangeStart = 400;

    /// <summary>Lowest HTTP status code above the client error range (exclusive upper bound).</summary>
    public const int ClientErrorRangeEnd = 500;

    /// <summary>Error code for an invalid base URL in client configuration.</summary>
    public const string ErrorCodeInvalidBaseUrl = "INVALID_BASE_URL";

    /// <summary>Error code for a null client configuration.</summary>
    public const string ErrorCodeConfigNull = "HTTP_CLIENT_CONFIG_NULL";

    /// <summary>Error code for an HTTP request that failed with an unrecoverable exception.</summary>
    public const string ErrorCodeRequestFailed = "HTTP_REQUEST_FAILED";
}

/// <summary>
/// Factory for creating and managing HTTP clients with standardized configuration.
/// Provides connection pooling, timeout management, and retry policies for
/// external API communication. Each named client has its own configuration.
/// </summary>
public interface IHttpClientFactory
{
    /// <summary>
    /// Gets or creates a named HTTP client with configured defaults.
    /// </summary>
    HttpClient GetClient(string name = HttpClientConstants.DefaultClientName);

    /// <summary>
    /// Registers a custom HTTP client configuration.
    /// </summary>
    /// <exception cref="ConfigurationException">Thrown when configuration is invalid.</exception>
    void RegisterClient(string name, HttpClientConfig config);
}

/// <summary>
/// Configuration for an HTTP client including base URL, timeouts, and headers.
/// </summary>
public class HttpClientConfig
{
    /// <summary>
    /// Base URL for API requests.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Request timeout in seconds. Default is 30 seconds.
    /// </summary>
    public int TimeoutSeconds { get; set; } = HttpClientConstants.DefaultTimeoutSeconds;

    /// <summary>
    /// Default headers to include with every request.
    /// </summary>
    public Dictionary<string, string> DefaultHeaders { get; set; } = new();

    /// <summary>
    /// Maximum number of retry attempts for failed requests.
    /// </summary>
    public int MaxRetries { get; set; } = HttpClientConstants.DefaultMaxRetries;

    /// <summary>
    /// Delay in milliseconds before the first retry. Subsequent retries use exponential backoff.
    /// </summary>
    public int RetryDelayMs { get; set; } = HttpClientConstants.DefaultRetryDelayMs;
}

/// <summary>
/// Implementation of HTTP client factory using built-in IHttpClientFactory pattern.
/// </summary>
public class StandardHttpClientFactory : IHttpClientFactory
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly Dictionary<string, HttpClientConfig> _configs = new();
    private readonly ILogger<StandardHttpClientFactory> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="StandardHttpClientFactory"/> class.
    /// </summary>
    /// <param name="httpClientFactory">The underlying HTTP client factory used to create clients.</param>
    /// <param name="logger">The logger used to record factory activity.</param>
    public StandardHttpClientFactory(
        IHttpClientFactory httpClientFactory,
        ILogger<StandardHttpClientFactory> logger)
    {
        _httpClientFactory = ArgumentNullException.ThrowIfNull(httpClientFactory);
        _logger = ArgumentNullException.ThrowIfNull(logger);
    }

    /// <summary>
    /// Gets or creates an HTTP client with registered configuration.
    /// Applies base URL and default headers if configured.
    /// </summary>
    /// <exception cref="ConfigurationException">Thrown when client configuration is invalid.</exception>
    public HttpClient GetClient(string name = HttpClientConstants.DefaultClientName)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (string.IsNullOrEmpty(name))
            throw new ArgumentException("Client name cannot be null or empty", nameof(name));

        var client = _httpClientFactory.GetHttpClient(name);

        if (_configs.TryGetValue(name, out var config))
        {
            // Set base URL if configured
            if (!string.IsNullOrEmpty(config.BaseUrl))
            {
                try
                {
                    client.BaseAddress = new Uri(config.BaseUrl);
                }
                catch (UriFormatException ex)
                {
                    throw new ConfigurationException(
                        $"Invalid base URL format for HTTP client '{name}': {config.BaseUrl}",
                        HttpClientConstants.ErrorCodeInvalidBaseUrl,
                        "BaseUrl",
                        config.BaseUrl,
                        ex);
                }
            }

            // Set timeout
            client.Timeout = TimeSpan.FromSeconds(config.TimeoutSeconds);

            // Add default headers
            foreach (var header in config.DefaultHeaders)
            {
                if (!client.DefaultRequestHeaders.Contains(header.Key))
                    client.DefaultRequestHeaders.Add(header.Key, header.Value);
            }
        }

        _logger.LogDebug("Created HTTP client: {ClientName}", name);
        return client;
    }

    /// <summary>
    /// Registers a custom HTTP client configuration.
    /// </summary>
    /// <exception cref="ConfigurationException">Thrown when configuration is invalid.</exception>
    public void RegisterClient(string name, HttpClientConfig config)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(config);

        if (string.IsNullOrEmpty(name))
            throw new ArgumentException("Client name cannot be null or empty");

        if (config == null)
            throw new ConfigurationException("HTTP client configuration cannot be null", HttpClientConstants.ErrorCodeConfigNull);

        if (string.IsNullOrEmpty(config.BaseUrl) && config.DefaultHeaders.Count == 0)
            _logger.LogWarning("HTTP client '{ClientName}' registered without base URL or headers", name);

        _configs[name] = config;
        _logger.LogInformation("Registered HTTP client: {ClientName} -> {BaseUrl}", name, config.BaseUrl);
    }
}

/// <summary>
/// Helper extension for making HTTP requests with automatic retry logic.
/// </summary>
public static class HttpClientExtensions
{
    /// <summary>
    /// Makes a GET request with automatic retry on transient failures.
    /// </summary>
    /// <exception cref="WorkflowException">Thrown when request fails after all retries.</exception>
    public static async Task<HttpResponseMessage> GetWithRetryAsync(
        this HttpClient client,
        string requestUri,
        int maxRetries = HttpClientConstants.DefaultMaxRetries,
        int delayMs = HttpClientConstants.DefaultRetryDelayMs,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrEmpty(requestUri);

        return await ExecuteWithRetryAsync(
            () => client.GetAsync(requestUri),
            maxRetries,
            delayMs,
            logger);
    }

    /// <summary>
    /// Makes a POST request with automatic retry on transient failures.
    /// </summary>
    /// <exception cref="WorkflowException">Thrown when request fails after all retries.</exception>
    public static async Task<HttpResponseMessage> PostWithRetryAsync(
        this HttpClient client,
        string requestUri,
        HttpContent content,
        int maxRetries = HttpClientConstants.DefaultMaxRetries,
        int delayMs = HttpClientConstants.DefaultRetryDelayMs,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrEmpty(requestUri);
        ArgumentNullException.ThrowIfNull(content);

        return await ExecuteWithRetryAsync(
            () => client.PostAsync(requestUri, content),
            maxRetries,
            delayMs,
            logger);
    }

    /// <summary>
    /// Executes an HTTP request with exponential backoff retry logic.
    /// Retries on transient failures (timeouts, 5xx errors).
    /// </summary>
    /// <exception cref="WorkflowException">Thrown when request fails after all retries.</exception>
    private static async Task<HttpResponseMessage> ExecuteWithRetryAsync(
        Func<Task<HttpResponseMessage>> request,
        int maxRetries,
        int delayMs,
        ILogger? logger)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (maxRetries < 0)
            throw new ArgumentException("Max retries cannot be negative", nameof(maxRetries));

        int attempt = 0;
        while (true)
        {
            try
            {
                attempt++;
                var response = await request();

                // Success on 2xx or non-transient errors
                if (response.IsSuccessStatusCode || ShouldNotRetry(response.StatusCode))
                    return response;

                // Transient error - retry if attempts remaining
                if (attempt < maxRetries)
                {
                    var delayForThisAttempt = delayMs * (int)Math.Pow(HttpClientConstants.BackoffBase, attempt - 1);
                    logger?.LogWarning(
                        "HTTP request failed with {StatusCode}. Attempt {Attempt}/{MaxRetries}. Retrying in {DelayMs}ms",
                        response.StatusCode,
                        attempt,
                        maxRetries,
                        delayForThisAttempt);

                    await Task.Delay(delayForThisAttempt);
                    continue;
                }

                return response;
            }
            catch (HttpRequestException ex) when (attempt < maxRetries)
            {
                var delayForThisAttempt = delayMs * (int)Math.Pow(HttpClientConstants.BackoffBase, attempt - 1);
                logger?.LogWarning(ex,
                    "HTTP request failed with exception. Attempt {Attempt}/{MaxRetries}. Retrying in {DelayMs}ms",
                    attempt,
                    maxRetries,
                    delayForThisAttempt);

                await Task.Delay(delayForThisAttempt);
            }
            catch (TaskCanceledException ex) when (attempt < maxRetries)
            {
                var delayForThisAttempt = delayMs * (int)Math.Pow(HttpClientConstants.BackoffBase, attempt - 1);
                logger?.LogWarning(ex,
                    "HTTP request timed out. Attempt {Attempt}/{MaxRetries}. Retrying in {DelayMs}ms",
                    attempt,
                    maxRetries,
                    delayForThisAttempt);

                await Task.Delay(delayForThisAttempt);
            }
            catch (Exception ex)
            {
                logger?.LogError(ex, "HTTP request failed with unrecoverable exception");
                throw new WorkflowException(
                    $"HTTP request failed after {attempt} attempt(s): {ex.Message}",
                    HttpClientConstants.ErrorCodeRequestFailed,
                    null,
                    ex);
            }
        }
    }

    /// <summary>
    /// Determines if an HTTP status code should trigger a retry.
    /// Returns true for transient errors, false for permanent errors.
    /// </summary>
    private static bool ShouldNotRetry(System.Net.HttpStatusCode statusCode)
    {
        // Don't retry client errors (4xx) except 408 (timeout) and 429 (rate limit)
        return (int)statusCode >= HttpClientConstants.ClientErrorRangeStart
            && (int)statusCode < HttpClientConstants.ClientErrorRangeEnd
            && statusCode != System.Net.HttpStatusCode.RequestTimeout
            && statusCode != System.Net.HttpStatusCode.TooManyRequests;
    }
}