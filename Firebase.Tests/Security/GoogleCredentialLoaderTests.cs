using System.Security.Cryptography;
using System.Text.Json;
using Firebase.Security;
using Google.Apis.Auth.OAuth2;

namespace Firebase.Tests.Security;

public class GoogleCredentialLoaderTests
{
    private static string CreateSyntheticServiceAccountJson(string type = "service_account")
    {
        using var rsa = RSA.Create(2048);
        var privateKeyPem = rsa.ExportPkcs8PrivateKeyPem();
        return JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["type"] = type,
            ["project_id"] = "synthetic-test-project",
            ["private_key_id"] = "synthetic-key-id",
            ["private_key"] = privateKeyPem,
            ["client_email"] = "synthetic@synthetic-test-project.iam.gserviceaccount.com",
            ["client_id"] = "123456789012345678901",
            ["auth_uri"] = "https://accounts.google.com/o/oauth2/auth",
            ["token_uri"] = "https://oauth2.googleapis.com/token"
        });
    }

    [Fact]
    public void LoadFromJson_AcceptsSyntheticServiceAccount()
    {
        var json = CreateSyntheticServiceAccountJson();
        var credential = GoogleCredentialLoader.LoadFromJson(json);
        Assert.NotNull(credential);
    }

    [Fact]
    public void LoadFromFile_AcceptsSyntheticServiceAccount()
    {
        var path = Path.Combine(Path.GetTempPath(), $"synthetic-sa-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, CreateSyntheticServiceAccountJson());
            var credential = GoogleCredentialLoader.LoadFromFile(path);
            Assert.NotNull(credential);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Theory]
    [InlineData("authorized_user")]
    [InlineData("external_account")]
    [InlineData("")]
    public void LoadFromJson_RejectsNonServiceAccountTypes(string credentialType)
    {
        var json = CreateSyntheticServiceAccountJson(credentialType);
        Assert.Throws<InvalidOperationException>(() => GoogleCredentialLoader.LoadFromJson(json));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void LoadFromJson_RejectsEmptyInput(string json)
    {
        Assert.Throws<ArgumentException>(() => GoogleCredentialLoader.LoadFromJson(json));
    }

    [Fact]
    public void LoadFromJson_RejectsMalformedJson()
    {
        Assert.ThrowsAny<JsonException>(() => GoogleCredentialLoader.LoadFromJson("{not-json"));
    }

    [Fact]
    public void Resolve_FollowsSourcePriorityAndDevelopmentGuard()
    {
        var jsonCred = GoogleCredential.FromAccessToken("from-json");
        var fileCred = GoogleCredential.FromAccessToken("from-file");
        var defaultCred = GoogleCredential.FromAccessToken("from-adc");

        // 1. Explicit JSON wins even in Development when file exists
        var resolved1 = GoogleCredentialLoader.Resolve("{}", true, "dev.json",
            _ => true, _ => jsonCred, _ => fileCred, () => defaultCred);
        Assert.Same(jsonCred, resolved1);

        // 2. Development file used when JSON absent and file exists
        var resolved2 = GoogleCredentialLoader.Resolve(null, true, "dev.json",
            _ => true, _ => jsonCred, _ => fileCred, () => defaultCred);
        Assert.Same(fileCred, resolved2);

        // 3. Outside Development, dev file is ignored even if it exists -> ADC
        var resolved3 = GoogleCredentialLoader.Resolve(null, false, "dev.json",
            _ => true, _ => jsonCred, _ => fileCred, () => defaultCred);
        Assert.Same(defaultCred, resolved3);

        // 4. Development without file -> ADC
        var resolved4 = GoogleCredentialLoader.Resolve(null, true, "dev.json",
            _ => false, _ => jsonCred, _ => fileCred, () => defaultCred);
        Assert.Same(defaultCred, resolved4);
    }
}
