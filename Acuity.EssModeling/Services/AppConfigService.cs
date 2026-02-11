using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Acuity.EssModeling.Services;

/// <summary>
/// Application configuration model for AI provider API keys.
/// Sensitive fields are encrypted at rest in app_configuration.json.
/// </summary>
public class AppConfiguration
{
    /// <summary>Active AI provider: "openai" or "gemini"</summary>
    public string SelectedProvider { get; set; } = "openai";

    // OpenAI
    public string? OpenAiApiKey { get; set; }
    public string OpenAiModel { get; set; } = "gpt-4o";

    // Google Gemini
    public string? GeminiApiKey { get; set; }
    public string GeminiModel { get; set; } = "gemini-2.0-flash";
}

/// <summary>
/// Serialized form stored on disk (keys encrypted).
/// </summary>
internal class EncryptedAppConfiguration
{
    public string? SelectedProvider { get; set; }
    public string? OpenAiApiKeyEncrypted { get; set; }
    public string? OpenAiModel { get; set; }
    public string? GeminiApiKeyEncrypted { get; set; }
    public string? GeminiModel { get; set; }
}

/// <summary>
/// Manages application configuration with AES-256-GCM encrypted API keys.
/// </summary>
public class AppConfigService
{
    private readonly string _configPath;
    private readonly byte[] _encryptionKey;
    private readonly ILogger<AppConfigService> _logger;
    private AppConfiguration? _cached;
    private readonly SemaphoreSlim _lock = new(1, 1);

    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        WriteIndented = true
    };

    public AppConfigService(IWebHostEnvironment env, ILogger<AppConfigService> logger)
    {
        _logger = logger;
        _configPath = Path.Combine(env.ContentRootPath, "..", "db", "app_configuration.json");
        _encryptionKey = DeriveKey(env.ContentRootPath);
    }

    /// <summary>
    /// Load the current application configuration (decrypted).
    /// </summary>
    public async Task<AppConfiguration> LoadAsync()
    {
        if (_cached != null) return _cached;

        await _lock.WaitAsync();
        try
        {
            if (_cached != null) return _cached;

            if (!File.Exists(_configPath))
            {
                _cached = new AppConfiguration();
                return _cached;
            }

            var json = await File.ReadAllTextAsync(_configPath);
            var encrypted = JsonSerializer.Deserialize<EncryptedAppConfiguration>(json);
            if (encrypted == null)
            {
                _cached = new AppConfiguration();
                return _cached;
            }

            _cached = new AppConfiguration
            {
                SelectedProvider = encrypted.SelectedProvider ?? "openai",
                OpenAiApiKey = Decrypt(encrypted.OpenAiApiKeyEncrypted),
                OpenAiModel = encrypted.OpenAiModel ?? "gpt-4o",
                GeminiApiKey = Decrypt(encrypted.GeminiApiKeyEncrypted),
                GeminiModel = encrypted.GeminiModel ?? "gemini-2.0-flash"
            };

            _logger.LogInformation("Loaded app configuration from {Path}", _configPath);
            return _cached;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load app configuration");
            _cached = new AppConfiguration();
            return _cached;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Save the application configuration (encrypting sensitive fields).
    /// </summary>
    public async Task SaveAsync(AppConfiguration config)
    {
        await _lock.WaitAsync();
        try
        {
            var encrypted = new EncryptedAppConfiguration
            {
                SelectedProvider = config.SelectedProvider,
                OpenAiApiKeyEncrypted = Encrypt(config.OpenAiApiKey),
                OpenAiModel = config.OpenAiModel,
                GeminiApiKeyEncrypted = Encrypt(config.GeminiApiKey),
                GeminiModel = config.GeminiModel
            };

            var dir = Path.GetDirectoryName(_configPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var json = JsonSerializer.Serialize(encrypted, _jsonOptions);
            await File.WriteAllTextAsync(_configPath, json);
            _cached = config;

            _logger.LogInformation("Saved app configuration to {Path}", _configPath);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Test an API key by making a lightweight request to the provider.
    /// Returns null on success, or an error message on failure.
    /// </summary>
    public async Task<string?> TestConnectionAsync(string provider, string apiKey)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            return "API key is empty.";

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };

        try
        {
            if (provider.Equals("openai", StringComparison.OrdinalIgnoreCase))
            {
                http.DefaultRequestHeaders.Add("Authorization", $"Bearer {apiKey}");
                var response = await http.GetAsync("https://api.openai.com/v1/models");
                if (!response.IsSuccessStatusCode)
                {
                    var body = await response.Content.ReadAsStringAsync();
                    return $"OpenAI returned {(int)response.StatusCode}: {body[..Math.Min(200, body.Length)]}";
                }
                return null; // Success
            }
            else if (provider.Equals("gemini", StringComparison.OrdinalIgnoreCase))
            {
                var response = await http.GetAsync(
                    $"https://generativelanguage.googleapis.com/v1beta/models?key={apiKey}");
                if (!response.IsSuccessStatusCode)
                {
                    var body = await response.Content.ReadAsStringAsync();
                    return $"Gemini returned {(int)response.StatusCode}: {body[..Math.Min(200, body.Length)]}";
                }
                return null; // Success
            }

            return $"Unknown provider: {provider}";
        }
        catch (Exception ex)
        {
            return $"Connection failed: {ex.Message}";
        }
    }

    /// <summary>
    /// Check if a specific provider is configured (has a non-empty key).
    /// </summary>
    public async Task<bool> IsConfiguredAsync(string provider)
    {
        var config = await LoadAsync();
        return provider.ToLower() switch
        {
            "openai" => !string.IsNullOrWhiteSpace(config.OpenAiApiKey),
            "gemini" => !string.IsNullOrWhiteSpace(config.GeminiApiKey),
            _ => false
        };
    }

    // ── Encryption ──

    private static byte[] DeriveKey(string contentRootPath)
    {
        // Machine-stable salt derived from the content root path
        var saltSource = $"EssModeling:{Environment.MachineName}:{contentRootPath}";
        var salt = SHA256.HashData(Encoding.UTF8.GetBytes(saltSource));

        // Derive a 256-bit key
        using var kdf = new Rfc2898DeriveBytes(
            Encoding.UTF8.GetBytes("AcuityEssModelingEncryptionKey"),
            salt, 100_000, HashAlgorithmName.SHA256);

        return kdf.GetBytes(32); // 256 bits
    }

    private string? Encrypt(string? plaintext)
    {
        if (string.IsNullOrEmpty(plaintext)) return null;

        var nonce = new byte[12]; // 96-bit nonce for AES-GCM
        RandomNumberGenerator.Fill(nonce);

        var plaintextBytes = Encoding.UTF8.GetBytes(plaintext);
        var ciphertext = new byte[plaintextBytes.Length];
        var tag = new byte[16]; // 128-bit auth tag

        using var aes = new AesGcm(_encryptionKey, 16);
        aes.Encrypt(nonce, plaintextBytes, ciphertext, tag);

        // Format: base64(nonce + ciphertext + tag)
        var result = new byte[nonce.Length + ciphertext.Length + tag.Length];
        nonce.CopyTo(result, 0);
        ciphertext.CopyTo(result, nonce.Length);
        tag.CopyTo(result, nonce.Length + ciphertext.Length);

        return Convert.ToBase64String(result);
    }

    private string? Decrypt(string? encrypted)
    {
        if (string.IsNullOrEmpty(encrypted)) return null;

        try
        {
            var data = Convert.FromBase64String(encrypted);
            if (data.Length < 28) return null; // minimum: 12 nonce + 0 cipher + 16 tag

            var nonce = data[..12];
            var tag = data[^16..];
            var ciphertext = data[12..^16];

            var plaintext = new byte[ciphertext.Length];
            using var aes = new AesGcm(_encryptionKey, 16);
            aes.Decrypt(nonce, ciphertext, tag, plaintext);

            return Encoding.UTF8.GetString(plaintext);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to decrypt configuration value");
            return null;
        }
    }
}
