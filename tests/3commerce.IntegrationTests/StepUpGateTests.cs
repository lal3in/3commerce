using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ThreeCommerce.BuildingBlocks.Infrastructure.Authz;

namespace ThreeCommerce.IntegrationTests;

/// <summary>
/// Unit lane — the step-up PEP (ADR-0085, audit B6 / D7): a sensitive admin action needs the <c>mfa</c> posture
/// <c>enrolled</c> and an <c>auth_time</c> in the last 10 minutes; otherwise a 403 problem with errorCode
/// <c>step_up_required</c> (or <c>mfa_enrollment_required</c> when the MFA policy demands a factor the caller lacks). A
/// caller with no factor whose policy doesn't require one passes, with a security-log warning. Missing claims fail closed.
/// </summary>
public sealed class StepUpGateTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan TenMinutes = TimeSpan.FromMinutes(10);

    private static ClaimsPrincipal Caller(string? posture, DateTimeOffset? authTime)
    {
        var claims = new List<Claim> { new("sub", Guid.CreateVersion7().ToString()), new("role", "admin"), new("tenant", Guid.Empty.ToString()) };
        if (posture is not null)
        {
            claims.Add(new Claim(StepUpGate.PostureClaim, posture));
        }

        if (authTime is { } at)
        {
            claims.Add(new Claim(StepUpGate.AuthTimeClaim, at.ToUnixTimeSeconds().ToString(), ClaimValueTypes.Integer64));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
    }

    [Theory]
    [InlineData(0, StepUpVerdict.Fresh)]
    [InlineData(-9 * 60, StepUpVerdict.Fresh)]
    [InlineData(-10 * 60, StepUpVerdict.Fresh)]           // the window's edge is inside
    [InlineData(-10 * 60 - 1, StepUpVerdict.Required)]    // one second past it
    [InlineData(-60 * 60, StepUpVerdict.Required)]
    [InlineData(20, StepUpVerdict.Fresh)]                 // a little clock skew
    [InlineData(5 * 60, StepUpVerdict.Required)]          // a future auth_time is not trusted
    public void An_enrolled_caller_is_fresh_only_within_ten_minutes(int ageSeconds, StepUpVerdict expected) =>
        Assert.Equal(expected, StepUpGate.Evaluate(Caller("enrolled", Now.AddSeconds(ageSeconds)), Now, TenMinutes));

    [Fact]
    public void Postures_decide_before_the_time()
    {
        Assert.Equal(StepUpVerdict.Required, StepUpGate.Evaluate(Caller("enrolled", null), Now, TenMinutes));
        Assert.Equal(StepUpVerdict.Exempt, StepUpGate.Evaluate(Caller("none", null), Now, TenMinutes));
        Assert.Equal(StepUpVerdict.EnrollmentRequired, StepUpGate.Evaluate(Caller("required", Now), Now, TenMinutes));
        // No posture (an older gateway/Identity) or an unknown one: fail closed, even with a fresh auth_time.
        Assert.Equal(StepUpVerdict.Required, StepUpGate.Evaluate(Caller(null, Now), Now, TenMinutes));
        Assert.Equal(StepUpVerdict.Required, StepUpGate.Evaluate(Caller("pwd", Now), Now, TenMinutes));
    }

    [Fact]
    public void A_stale_caller_gets_a_403_problem_with_the_step_up_code_and_a_security_line()
    {
        var logger = new CapturingLogger<StepUpGate>();
        var gate = Gate(logger);

        var refused = gate.DenyUnlessFresh(Caller("enrolled", Now.AddMinutes(-11)), "payments.refund.request");

        Assert.NotNull(refused);
        Assert.Equal(StatusCodes.Status403Forbidden, refused.StatusCode);
        Assert.Equal(StepUpGate.RequiredErrorCode, refused.ProblemDetails.Extensions["errorCode"]);
        Assert.Equal("payments.refund.request", refused.ProblemDetails.Extensions["action"]);
        Assert.Equal(600, refused.ProblemDetails.Extensions["maxAgeSeconds"]);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("step-up required"));
    }

    [Fact]
    public void A_caller_the_policy_requires_to_enrol_gets_the_enrolment_code()
    {
        var refused = Gate(new CapturingLogger<StepUpGate>()).DenyUnlessFresh(Caller("required", null), "identity.rbac.role.create");

        Assert.Equal(StepUpGate.EnrollmentRequiredErrorCode, refused!.ProblemDetails.Extensions["errorCode"]);
    }

    [Fact]
    public void An_exempt_caller_passes_with_a_warning_naming_the_action_and_a_fresh_one_silently()
    {
        var logger = new CapturingLogger<StepUpGate>();
        var gate = Gate(logger);

        Assert.Null(gate.DenyUnlessFresh(Caller("none", null), "identity.user.reset_password"));
        var warning = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Contains("identity.user.reset_password", warning.Message);
        Assert.Contains("WITHOUT step-up", warning.Message);

        Assert.Null(gate.DenyUnlessFresh(Caller("enrolled", Now.AddMinutes(-1)), "identity.user.reset_password"));
        Assert.Single(logger.Entries);
    }

    [Fact]
    public void The_window_is_configurable()
    {
        var gate = Gate(new CapturingLogger<StepUpGate>(), new Dictionary<string, string?> { ["StepUp:MaxAgeSeconds"] = "60" });

        Assert.Equal(TimeSpan.FromMinutes(1), gate.MaxAge);
        Assert.NotNull(gate.DenyUnlessFresh(Caller("enrolled", Now.AddMinutes(-2)), "x"));
    }

    [Fact]
    public async Task The_endpoint_filter_refuses_before_the_handler_runs()
    {
        var handled = 0;
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<TimeProvider>(new FixedClock(Now));
        builder.Services.AddStepUpGate();
        await using var app = builder.Build();
        app.Use((context, next) =>
        {
            var posture = context.Request.Headers["X-Posture"].ToString();
            var age = int.Parse(context.Request.Headers["X-Age"].ToString());
            context.User = Caller(posture, Now.AddSeconds(-age));
            return next(context);
        });
        app.MapPost("/sensitive", () =>
        {
            handled++;
            return TypedResults.NoContent();
        }).RequireStepUp("test.sensitive");
        await app.StartAsync();
        var client = app.GetTestClient();

        var stale = await client.SendAsync(Post("enrolled", 3600));
        Assert.Equal(HttpStatusCode.Forbidden, stale.StatusCode);
        Assert.Equal("application/problem+json", stale.Content.Headers.ContentType?.MediaType);
        var problem = await stale.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(StepUpGate.RequiredErrorCode, problem.GetProperty("errorCode").GetString());
        Assert.Equal(0, handled);

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Post("enrolled", 30))).StatusCode);
        Assert.Equal(1, handled);
        await app.StopAsync();

        static HttpRequestMessage Post(string posture, int age) => new(HttpMethod.Post, "/sensitive")
        {
            Headers = { { "X-Posture", posture }, { "X-Age", age.ToString() } },
        };
    }

    private static StepUpGate Gate(ILogger<StepUpGate> logger, Dictionary<string, string?>? settings = null) =>
        new(new FixedClock(Now), new ConfigurationBuilder().AddInMemoryCollection(settings ?? []).Build(), logger);

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
