using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using TypeWhisper.WinUI.Platform;

namespace TypeWhisper.PluginSDK.Portable.Tests;

// Licenses while an organization turned off automatic online checks, against a fake licensing service.
// Keys starting with SUP- are supporter keys, every other key is commercial.
public sealed class LicenseChecksOnRequestTests : IDisposable
{
    private const string CommercialBenefit = "5138b20a-57ba-48aa-a664-2139cd6df0de";
    private const string SupporterBenefit = "0c695b7a-2f3a-4797-81c7-1410dbb76cc2";
    private readonly string _directory = Directory.CreateTempSubdirectory("TypeWhisperLicenseChecks").FullName;
    private readonly FakeLicensing _licensing = new();
    private bool _automatic;

    [Fact]
    public async Task TheManagedKeyActivatesOnceAndIsNotCheckedAgainAtTheNextStarts()
    {
        var first = await StartAsync("ORG-1");

        Assert.True(first.HasCommercialLicense);
        Assert.Equal(["activate:ORG-1", "validate:ORG-1"], _licensing.TakeCalls());

        var second = await StartAsync("ORG-1");
        Age(second, days: 400);
        var third = await StartAsync("ORG-1");

        Assert.True(third.IsLicenseManaged);
        Assert.False(third.ManagedLicenseFailed);
        Assert.True(third.HasCommercialLicense);
        Assert.Empty(_licensing.TakeCalls());
    }

    [Fact]
    public async Task ManualLicensesAreNotCheckedAtTheStartEvenLongAfterTheirLastCheck()
    {
        var service = Create();
        await service.ActivateAnyLicenseKeyAsync("COM-1");
        await service.ActivateAnyLicenseKeyAsync("SUP-1");
        Age(service, days: 400);
        _licensing.TakeCalls();

        var restarted = await StartAsync(null);

        Assert.True(restarted.HasCommercialLicense);
        Assert.True(restarted.HasSupporterLicense);
        Assert.Empty(_licensing.TakeCalls());
    }

    [Theory]
    [InlineData(Answer.NoNetwork)]
    [InlineData(Answer.ServerError)]
    [InlineData(Answer.WrongVersion)]
    [InlineData(Answer.NoStatus)]
    [InlineData(Answer.NotJson)]
    public async Task ARequestedCheckWithoutARealAnswerKeepsTheLicense(Answer answer)
    {
        var service = Create();
        await service.ActivateAnyLicenseKeyAsync("COM-1");
        await service.ActivateAnyLicenseKeyAsync("SUP-1");
        Age(service, days: 400);
        _licensing.Validation = answer;

        await service.RefreshCommercialLicenseAsync();
        await service.RefreshSupporterLicenseAsync();

        Assert.True(service.HasCommercialLicense);
        Assert.NotNull(service.CommercialRefreshError);
        Assert.True(service.HasSupporterLicense);
        Assert.NotNull(service.SupporterRefreshError);
        var restarted = await StartAsync(null);
        Assert.True(restarted.HasCommercialLicense);
        Assert.True(restarted.HasSupporterLicense);
    }

    [Theory]
    [InlineData(Answer.NoNetwork)]
    [InlineData(Answer.ServerError)]
    public async Task ARequestedCheckOfTheManagedLicenseReportsTheFailureAndKeepsIt(Answer answer)
    {
        var service = await StartAsync("ORG-1");
        Age(service, days: 400);
        _licensing.Validation = answer;
        _licensing.TakeCalls();

        await service.ReconcileManagedLicenseAsync("ORG-1", requested: true);

        Assert.Equal(["validate:ORG-1"], _licensing.TakeCalls());
        Assert.True(service.HasCommercialLicense);
        Assert.False(service.ManagedLicenseFailed);
        Assert.NotNull(service.CommercialRefreshError);
    }

    [Theory]
    [InlineData("ORG-1")]
    // The policy cannot be read just now, so the page asks for the stored license itself.
    [InlineData(null)]
    public async Task TheManagedKeyIsNeverShownWhenTheServerSendsItBack(string? readableKey)
    {
        var service = await StartAsync("ORG-1");
        _licensing.Validation = Answer.ErrorWithTheKey;

        if (readableKey is null) await service.RefreshCommercialLicenseAsync();
        else await service.ReconcileManagedLicenseAsync(readableKey, requested: true);

        Assert.True(service.HasCommercialLicense);
        Assert.NotNull(service.CommercialRefreshError);
        Assert.DoesNotContain("ORG-1", service.CommercialRefreshError, StringComparison.Ordinal);
        Assert.Contains("stays as it is", service.CommercialRefreshError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AKeyOfTheUserStillShowsTheReasonFromTheServer()
    {
        var service = Create();
        await service.ActivateAnyLicenseKeyAsync("COM-1");
        _licensing.Validation = Answer.ServerError;

        await service.RefreshCommercialLicenseAsync();

        Assert.Equal("unavailable", service.CommercialRefreshError);
    }

    [Fact]
    public async Task ARequestedCheckThatEndsTheManagedLicenseDoesNotSayThatItStays()
    {
        var service = await StartAsync("ORG-1");
        _licensing.Validation = Answer.UnknownBenefit;

        await service.ReconcileManagedLicenseAsync("ORG-1", requested: true);

        Assert.Equal(LicenseStatus.Expired, service.CommercialStatus);
        Assert.NotNull(service.CommercialRefreshError);
        Assert.DoesNotContain("stays as it is", service.CommercialRefreshError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnExpiredManagedLicenseSaysWhyItStaysExpired()
    {
        var service = await StartAsync("ORG-1");
        _licensing.Validation = Answer.UnknownBenefit;
        await service.ReconcileManagedLicenseAsync("ORG-1", requested: true);
        var reason = service.CommercialRefreshError;
        Assert.Equal(LicenseStatus.Expired, service.CommercialStatus);

        await service.ReconcileManagedLicenseAsync("ORG-1", requested: true);

        Assert.Equal(LicenseStatus.Expired, service.CommercialStatus);
        Assert.Equal(reason, service.CommercialRefreshError);
        // The answer of the server stays out of it.
        _licensing.Validation = Answer.ErrorWithTheKey;
        await service.ReconcileManagedLicenseAsync("ORG-1", requested: true);
        Assert.DoesNotContain("ORG-1", service.CommercialRefreshError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARequestedCheckAppliesARevokedAndLaterAValidAnswer()
    {
        var service = await StartAsync("ORG-1");
        _licensing.Validation = Answer.Revoked;
        await service.ReconcileManagedLicenseAsync("ORG-1", requested: true);

        Assert.Equal(LicenseStatus.Expired, service.CommercialStatus);
        Assert.Null(service.CommercialRefreshError);
        _licensing.TakeCalls();
        // The answer stays until somebody asks again.
        service = await StartAsync("ORG-1");
        Assert.Equal(LicenseStatus.Expired, service.CommercialStatus);
        Assert.Empty(_licensing.TakeCalls());

        _licensing.Validation = Answer.Granted;
        await service.ReconcileManagedLicenseAsync("ORG-1", requested: true);

        Assert.True(service.HasCommercialLicense);
        Assert.Equal(["validate:ORG-1"], _licensing.TakeCalls());
    }

    [Fact]
    public async Task ARequestedCheckActivatesTheManagedKeyAgainWhenItsActivationIsUnknown()
    {
        var service = await StartAsync("ORG-1");
        _licensing.TakeCalls();
        _licensing.UnknownActivations.Add("activation-1");

        await service.ReconcileManagedLicenseAsync("ORG-1", requested: true);

        Assert.True(service.HasCommercialLicense);
        Assert.Equal(["validate:ORG-1", "activate:ORG-1", "validate:ORG-1"], _licensing.TakeCalls());
    }

    [Fact]
    public async Task AnUnknownLicenseThatCannotBeActivatedAgainIsGone()
    {
        var service = await StartAsync("ORG-1");
        _licensing.UnknownActivations.Add("activation-1");
        _licensing.FailActivation = true;

        await service.ReconcileManagedLicenseAsync("ORG-1", requested: true);

        Assert.True(service.ManagedLicenseFailed);
        Assert.False(service.HasCommercialActivation);
        Assert.Equal(LicenseStatus.Unlicensed, service.CommercialStatus);
    }

    [Fact]
    public async Task AFailedActivationIsTriedAgainAtTheNextStart()
    {
        _licensing.FailActivation = true;
        var service = await StartAsync("ORG-1");
        Assert.True(service.ManagedLicenseFailed);
        Assert.Equal(["activate:ORG-1"], _licensing.TakeCalls());

        _licensing.FailActivation = false;
        service = await StartAsync("ORG-1");

        Assert.False(service.ManagedLicenseFailed);
        Assert.True(service.HasCommercialLicense);
    }

    [Fact]
    public async Task ANewManagedKeyReplacesThePreviousActivation()
    {
        await StartAsync("ORG-1");
        _licensing.TakeCalls();

        var service = await StartAsync("ORG-2");

        Assert.True(service.HasCommercialLicense);
        Assert.Equal(["activate:ORG-2", "validate:ORG-2", "deactivate:ORG-1"], _licensing.TakeCalls());
    }

    [Fact]
    public async Task ANewManagedKeyThatFailsKeepsThePreviousLicenseWithoutCheckingIt()
    {
        Age(await StartAsync("ORG-1"), days: 400);
        _licensing.TakeCalls();
        _licensing.FailActivation = true;

        var service = await StartAsync("ORG-2");

        Assert.True(service.ManagedLicenseFailed);
        Assert.True(service.HasCommercialLicense);
        Assert.Equal(["activate:ORG-2"], _licensing.TakeCalls());
    }

    [Fact]
    public async Task WhenChecksAreAllowedAgainAFailedCheckDoesNotEndTheLicenseAtOnce()
    {
        var service = await StartAsync("ORG-1");
        await service.ActivateAnyLicenseKeyAsync("SUP-1");
        Age(service, days: 400);
        _licensing.Validation = Answer.NoNetwork;
        _licensing.TakeCalls();
        _automatic = true;

        service = await StartAsync("ORG-1");

        Assert.Equal(["validate:ORG-1", "validate:SUP-1"], _licensing.TakeCalls().Distinct());
        Assert.True(service.HasCommercialLicense);
        Assert.True(service.HasSupporterLicense);

        // The full offline allowance counts from the moment the checks came back, also across a restart.
        ResumedDaysAgo(service, 29);
        service = await StartAsync("ORG-1");
        Assert.True(service.HasCommercialLicense);
        Assert.True(service.HasSupporterLicense);
        ResumedDaysAgo(service, 31);
        service = await StartAsync("ORG-1");
        Assert.Equal(LicenseStatus.Expired, service.CommercialStatus);
        Assert.Equal(LicenseStatus.Expired, service.SupporterStatus);
    }

    [Theory]
    [InlineData("COM-1", false)]
    [InlineData("SUP-1", false)]
    [InlineData("ORG-1", true)]
    public async Task ALicenseActivatedAfterAStartWithoutOneAlsoGetsTheFullAllowance(string key, bool managed)
    {
        var service = await StartAsync(null);
        if (managed) await service.ReconcileManagedLicenseAsync(key);
        else await service.ActivateAnyLicenseKeyAsync(key);
        Age(service, days: 400);
        _licensing.Validation = Answer.NoNetwork;
        _automatic = true;

        service = await StartAsync(managed ? key : null);

        Assert.True(service.HasCommercialLicense || service.HasSupporterLicense);
        ResumedDaysAgo(service, 31);
        service = await StartAsync(managed ? key : null);
        Assert.False(service.HasCommercialLicense || service.HasSupporterLicense);
    }

    [Fact]
    public async Task AllowingChecksAgainAsksNothingUntilTheNextStart()
    {
        var service = await StartAsync("ORG-1");
        Age(service, days: 400);
        _licensing.TakeCalls();
        _automatic = true;

        service.TrackAutomaticChecks();
        Assert.Empty(_licensing.TakeCalls());

        service = await StartAsync("ORG-1");
        Assert.Equal(["validate:ORG-1"], _licensing.TakeCalls());
        Assert.True(service.HasCommercialLicense);
    }

    [Fact]
    public async Task WithAutomaticChecksTheOfflineAllowanceIsUnchanged()
    {
        _automatic = true;
        var service = await StartAsync("ORG-1");
        _licensing.Validation = Answer.NoNetwork;

        Age(service, days: 36);
        Assert.True((await StartAsync("ORG-1")).HasCommercialLicense);
        Age(service, days: 38);
        Assert.Equal(LicenseStatus.Expired, (await StartAsync("ORG-1")).CommercialStatus);
    }

    // What the app does at every start.
    private async Task<LicenseService> StartAsync(string? managedKey)
    {
        var service = Create();
        await service.ReconcileManagedLicenseAsync(managedKey);
        await service.ValidateAllIfNeededAsync();
        return service;
    }

    private LicenseService Create() =>
        new(new HttpClient(_licensing) { Timeout = TimeSpan.FromSeconds(5) }, _directory, automaticChecksAllowed: () => _automatic);

    private static void Age(LicenseService service, int days)
    {
        Set(service, "_commercialLastValidated", DateTime.UtcNow.AddDays(-days));
        Set(service, "_supporterLastValidated", DateTime.UtcNow.AddDays(-days));
        service.SetUserType(service.UserType);
    }

    private static void ResumedDaysAgo(LicenseService service, int days)
    {
        Set(service, "_checksResumedAt", DateTime.UtcNow.AddDays(-days));
        service.SetUserType(service.UserType);
    }

    private static void Set(LicenseService service, string name, DateTime value)
    {
        var field = typeof(LicenseService).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        field.SetValue(service, value);
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    public enum Answer { Granted, Revoked, UnknownBenefit, NoNetwork, ServerError, ErrorWithTheKey, WrongVersion, NoStatus, NotJson }

    private sealed class FakeLicensing : HttpMessageHandler
    {
        private readonly List<string> _calls = [];
        private int _activations;

        public Answer Validation { get; set; }
        public bool FailActivation { get; set; }
        public HashSet<string> UnknownActivations { get; } = [];

        public string[] TakeCalls()
        {
            var calls = _calls.ToArray();
            _calls.Clear();
            return calls;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var key = body.RootElement.GetProperty("key").GetString()!;
            var operation = request.RequestUri!.Segments.Last();
            _calls.Add(operation + ":" + key);
            if (operation == "activate")
                return FailActivation
                    ? Json(HttpStatusCode.InternalServerError, """{"detail":"unavailable"}""")
                    : Json(HttpStatusCode.OK, $$"""{"id":"activation-{{++_activations}}"}""");
            if (operation == "deactivate") return new(HttpStatusCode.NoContent);
            if (UnknownActivations.Contains(body.RootElement.GetProperty("activation_id").GetString()!))
            {
                var missing = Json(HttpStatusCode.NotFound, """{"error":"ResourceNotFound","detail":"Not found"}""");
                missing.Headers.Add("Polar-Version", "2026-10");
                return missing;
            }
            var benefit = key.StartsWith("SUP-", StringComparison.Ordinal) ? SupporterBenefit : CommercialBenefit;
            return Validation switch
            {
                Answer.Granted => Json(HttpStatusCode.OK, $$"""{"status":"granted","benefit_id":"{{benefit}}"}"""),
                Answer.Revoked => Json(HttpStatusCode.OK, $$"""{"status":"revoked","benefit_id":"{{benefit}}"}"""),
                Answer.ServerError => Json(HttpStatusCode.InternalServerError, """{"detail":"unavailable"}"""),
                Answer.UnknownBenefit => Json(HttpStatusCode.OK, """{"status":"granted","benefit_id":"other"}"""),
                Answer.ErrorWithTheKey => Json(HttpStatusCode.UnprocessableEntity, $$"""{"detail":"Unknown key {{key}}"}"""),
                Answer.WrongVersion => Json(HttpStatusCode.NotFound, "{}"),
                Answer.NoStatus => Json(HttpStatusCode.OK, "{}"),
                Answer.NotJson => Json(HttpStatusCode.OK, "<html></html>"),
                _ => throw new HttpRequestException("offline"),
            };
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
