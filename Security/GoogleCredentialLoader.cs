using System.Text.Json;
using Google.Apis.Auth.OAuth2;

namespace Firebase.Security;

internal static class GoogleCredentialLoader
{
    private const string RequiredCredentialType = "service_account";

    internal static GoogleCredential LoadFromJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new ArgumentException("Google credential JSON cannot be empty.", nameof(json));

        EnsureServiceAccountType(json);
        return CredentialFactory.FromJson<ServiceAccountCredential>(json).ToGoogleCredential();
    }

    internal static GoogleCredential LoadFromFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("Google credential file path cannot be empty.", nameof(path));

        var json = File.ReadAllText(path);
        EnsureServiceAccountType(json);
        return CredentialFactory.FromFile<ServiceAccountCredential>(path).ToGoogleCredential();
    }

    internal static GoogleCredential Resolve(
        string? credentialsJson,
        bool isDevelopment,
        string developmentFilePath,
        Func<string, bool>? fileExists = null,
        Func<string, GoogleCredential>? fromJson = null,
        Func<string, GoogleCredential>? fromFile = null,
        Func<GoogleCredential>? getDefault = null)
    {
        if (!string.IsNullOrEmpty(credentialsJson))
            return (fromJson ?? LoadFromJson)(credentialsJson);

        if (isDevelopment && (fileExists ?? File.Exists)(developmentFilePath))
            return (fromFile ?? LoadFromFile)(developmentFilePath);

        return (getDefault ?? GoogleCredential.GetApplicationDefault)();
    }

    private static void EnsureServiceAccountType(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !document.RootElement.TryGetProperty("type", out var typeProp) ||
            typeProp.ValueKind != JsonValueKind.String ||
            !string.Equals(typeProp.GetString(), RequiredCredentialType, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Credencial de Google inválida: se requiere tipo service_account.");
        }
    }
}
