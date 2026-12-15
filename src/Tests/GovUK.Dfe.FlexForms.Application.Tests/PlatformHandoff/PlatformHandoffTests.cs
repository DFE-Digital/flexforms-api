using System.Security.Claims;
using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Enums;
using GovUK.Dfe.FlexForms.Application.PlatformHandoff;
using GovUK.Dfe.FlexForms.Domain.Common;
using GovUK.Dfe.FlexForms.Domain.Entities;
using GovUK.Dfe.FlexForms.Domain.Interfaces.Repositories;
using GovUK.Dfe.FlexForms.Domain.Services;
using GovUK.Dfe.FlexForms.Domain.Tenancy;
using GovUK.Dfe.FlexForms.Domain.ValueObjects;
using GovUK.Dfe.FlexForms.Infrastructure.Services;
using GovUK.Dfe.FlexForms.Application.Tests.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MockQueryable;
using NSubstitute;

namespace GovUK.Dfe.FlexForms.Application.Tests.PlatformHandoff;

public class PlatformHandoffTests
{
    private const string Email = "sa@education.gov.uk";
    private static readonly IDataProtectionProvider DataProtection = new EphemeralDataProtectionProvider();

    private readonly ManualClock _time = new(new DateTimeOffset(2026, 12, 15, 9, 0, 0, TimeSpan.Zero));
    private readonly TimedAtomicCacheStore _store;
    private readonly ITenantAccessAuditWriter _audit = Substitute.For<ITenantAccessAuditWriter>();
    private readonly IPlatformHandoffAssertionProtector _protector = new DataProtectionPlatformHandoffAssertionProtector(DataProtection);
    private readonly TenantConfiguration _source = Tenant("Source");
    private readonly TenantConfiguration _target = Tenant("Target");

    public PlatformHandoffTests() => _store = new TimedAtomicCacheStore(_time);

    private static TenantConfiguration Tenant(string name)
        => new(Guid.NewGuid(), name, new ConfigurationBuilder().Build(), Array.Empty<string>());

    private static IOptions<PlatformHandoffOptions> Options(bool enabled = true)
        => Microsoft.Extensions.Options.Options.Create(new PlatformHandoffOptions { Enabled = enabled });

    private static User UserWithRole(string email, bool superAdmin)
    {
        var roleId = superAdmin ? new RoleId(RoleConstants.AdminRoleId) : new RoleId(Guid.NewGuid());
        var user = new User(new UserId(Guid.NewGuid()), roleId, "Sam Admin", email, DateTime.UtcNow, null, null, null);
        user.GetType().GetProperty("Role")!.SetValue(user, new Role(roleId, superAdmin ? RoleNames.SuperAdmin : RoleNames.Admin));
        return user;
    }

    private CreatePlatformHandoffCommandHandler CreateHandler(
        bool platformAdmin = true,
        bool enabled = true,
        params string[] hostnames)
    {
        var permissions = Substitute.For<IPermissionCheckerService>();
        permissions.IsInteractivePlatformAdmin().Returns(platformAdmin);

        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Email, Email)], "Bearer"))
        };
        var httpAccessor = Substitute.For<IHttpContextAccessor>();
        httpAccessor.HttpContext.Returns(httpContext);

        var tenantAccessor = Substitute.For<ITenantContextAccessor>();
        tenantAccessor.CurrentTenant.Returns(_source);

        var tenants = Substitute.For<ITenantConfigurationProvider>();
        tenants.GetTenant(_target.Id).Returns(_target);

        var resolver = Substitute.For<ITenantHostnameResolver>();
        resolver.ListHostnamesForTenantAsync(_target.Id, Arg.Any<CancellationToken>())
            .Returns(hostnames.Length == 0 ? ["target.dev-flexforms.example"] : hostnames.ToList());

        return new CreatePlatformHandoffCommandHandler(
            permissions, httpAccessor, tenantAccessor, tenants, resolver, _store, _audit, Options(enabled), _time,
            NullLogger<CreatePlatformHandoffCommandHandler>.Instance);
    }

    private RedeemPlatformHandoffCommandHandler RedeemHandler(User? user = null, bool enabled = true)
    {
        var tenantAccessor = Substitute.For<ITenantContextAccessor>();
        tenantAccessor.CurrentTenant.Returns(_target);
        var users = Substitute.For<IEaRepository<User>>();
        users.Query().Returns(new List<User> { user ?? UserWithRole(Email, superAdmin: true) }.AsQueryable().BuildMock());

        return new RedeemPlatformHandoffCommandHandler(
            tenantAccessor, _store, users, _protector, _audit, Options(enabled), _time,
            NullLogger<RedeemPlatformHandoffCommandHandler>.Instance);
    }

    private PlatformHandoffAssertionValidator Validator(bool enabled = true)
        => new(_protector, Options(enabled), _time, NullLogger<PlatformHandoffAssertionValidator>.Instance);

    private async Task<string> IssueCodeAsync()
    {
        var issued = await CreateHandler().Handle(new CreatePlatformHandoffCommand(_target.Id), CancellationToken.None);
        Assert.True(issued.IsSuccess, issued.Error);
        return issued.Value![PlatformHandoffContract.CodeField];
    }

    [Fact]
    public async Task Create_SuperAdmin_ReturnsCodeAndHostname_AndAuditsBeforeIssuing()
    {
        var result = await CreateHandler().Handle(new CreatePlatformHandoffCommand(_target.Id), CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal("target.dev-flexforms.example", result.Value![PlatformHandoffContract.HostnameField]);
        Assert.Equal(43, result.Value[PlatformHandoffContract.CodeField].Length);
        Assert.Equal(_time.GetUtcNow().AddSeconds(60), DateTimeOffset.Parse(result.Value[PlatformHandoffContract.ExpiresAtField]));
        await _audit.Received(1).AppendAsync(
            _source.Id, Arg.Is<UserId?>(u => u == null), Email, PlatformHandoffContract.IssuedAction, Arg.Is<string?>(r => r == null),
            Arg.Is<UserId?>(u => u == null), Email, Arg.Is<string?>(d => d!.Contains(_target.Id.ToString())), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Create_NotPlatformAdmin_Forbidden_AndNothingStored()
    {
        var result = await CreateHandler(platformAdmin: false).Handle(new CreatePlatformHandoffCommand(_target.Id), CancellationToken.None);

        Assert.Equal(DomainErrorCode.Forbidden, result.ErrorCode);
        await _audit.DidNotReceiveWithAnyArgs().AppendAsync(default, default, default!, default!, default, default, default!);
    }

    [Fact]
    public async Task Create_Disabled_Forbidden()
    {
        var result = await CreateHandler(enabled: false).Handle(new CreatePlatformHandoffCommand(_target.Id), CancellationToken.None);

        Assert.Equal(DomainErrorCode.Forbidden, result.ErrorCode);
        Assert.Equal(PlatformHandoffContract.DisabledMessage, result.Error);
    }

    [Fact]
    public async Task Create_UnknownTenant_NotFound()
    {
        var result = await CreateHandler().Handle(new CreatePlatformHandoffCommand(Guid.NewGuid()), CancellationToken.None);

        Assert.Equal(DomainErrorCode.NotFound, result.ErrorCode);
    }

    [Fact]
    public async Task Redeem_ValidCode_ReturnsAssertionForTargetTenant_Once()
    {
        var code = await IssueCodeAsync();
        var redeem = RedeemHandler();

        var first = await redeem.Handle(new RedeemPlatformHandoffCommand(code, "TARGET.dev-flexforms.example:443"), CancellationToken.None);
        var second = await redeem.Handle(new RedeemPlatformHandoffCommand(code, "target.dev-flexforms.example"), CancellationToken.None);

        Assert.True(first.IsSuccess, first.Error);
        Assert.Equal(Email, first.Value![PlatformHandoffContract.EmailField]);
        Assert.StartsWith(PlatformHandoffContract.AssertionPrefix, first.Value[PlatformHandoffContract.AssertionField]);
        Assert.False(second.IsSuccess);
        Assert.Equal(PlatformHandoffContract.InvalidCodeMessage, second.Error);

        var principal = Validator().Validate(first.Value[PlatformHandoffContract.AssertionField], _target.Id);
        Assert.Equal(Email, principal?.FindFirst(ClaimTypes.Email)?.Value);
        await _audit.Received(1).AppendAsync(
            _target.Id, Arg.Any<UserId?>(), Email, PlatformHandoffContract.RedeemedAction, RoleNames.SuperAdmin,
            Arg.Any<UserId?>(), Email, Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Redeem_OnAnotherHost_Refused_AndCodeIsSpent()
    {
        var code = await IssueCodeAsync();
        var redeem = RedeemHandler();

        var wrongHost = await redeem.Handle(new RedeemPlatformHandoffCommand(code, "evil.example"), CancellationToken.None);
        var retry = await redeem.Handle(new RedeemPlatformHandoffCommand(code, "target.dev-flexforms.example"), CancellationToken.None);

        Assert.Equal(PlatformHandoffContract.InvalidCodeMessage, wrongHost.Error);
        Assert.False(retry.IsSuccess);
    }

    [Fact]
    public async Task Redeem_AfterCodeLifetime_Refused()
    {
        var code = await IssueCodeAsync();
        _time.Advance(TimeSpan.FromSeconds(61));

        var result = await RedeemHandler().Handle(new RedeemPlatformHandoffCommand(code, "target.dev-flexforms.example"), CancellationToken.None);

        Assert.Equal(PlatformHandoffContract.InvalidCodeMessage, result.Error);
    }

    [Fact]
    public async Task Redeem_InAnotherTenant_Refused()
    {
        var code = await IssueCodeAsync();
        var otherTenantAccessor = Substitute.For<ITenantContextAccessor>();
        otherTenantAccessor.CurrentTenant.Returns(_source);
        var users = Substitute.For<IEaRepository<User>>();
        users.Query().Returns(new List<User> { UserWithRole(Email, true) }.AsQueryable().BuildMock());
        var otherTenant = new RedeemPlatformHandoffCommandHandler(
            otherTenantAccessor, _store, users, _protector, _audit, Options(), _time,
            NullLogger<RedeemPlatformHandoffCommandHandler>.Instance);

        var result = await otherTenant.Handle(new RedeemPlatformHandoffCommand(code, "target.dev-flexforms.example"), CancellationToken.None);

        Assert.Equal(PlatformHandoffContract.InvalidCodeMessage, result.Error);
    }

    [Fact]
    public async Task Redeem_UserNotSuperAdminInTargetDatabase_Forbidden()
    {
        var code = await IssueCodeAsync();

        var result = await RedeemHandler(UserWithRole(Email, superAdmin: false))
            .Handle(new RedeemPlatformHandoffCommand(code, "target.dev-flexforms.example"), CancellationToken.None);

        Assert.Equal(DomainErrorCode.Forbidden, result.ErrorCode);
        Assert.Equal(PlatformHandoffContract.NotSuperAdminMessage, result.Error);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("short")]
    [InlineData("!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!")]
    public async Task Redeem_MalformedCode_Refused(string? code)
    {
        var result = await RedeemHandler().Handle(new RedeemPlatformHandoffCommand(code, "target.dev-flexforms.example"), CancellationToken.None);

        Assert.Equal(PlatformHandoffContract.InvalidCodeMessage, result.Error);
    }

    [Fact]
    public async Task Redeem_Disabled_Forbidden()
    {
        var code = await IssueCodeAsync();

        var result = await RedeemHandler(enabled: false)
            .Handle(new RedeemPlatformHandoffCommand(code, "target.dev-flexforms.example"), CancellationToken.None);

        Assert.Equal(PlatformHandoffContract.DisabledMessage, result.Error);
    }

    private string Seal(Guid tenantId, TimeSpan lifetime)
        => PlatformHandoffContract.AssertionPrefix + _protector.Protect(new PlatformHandoffAssertion(
            1, tenantId, Email, _time.GetUtcNow(), _time.GetUtcNow() + lifetime, "id"));

    [Fact]
    public void Validator_AcceptsOnlyItsTenant_UntilExpiry_WhileEnabled()
    {
        var assertion = Seal(_target.Id, TimeSpan.FromMinutes(30));

        Assert.NotNull(Validator().Validate(assertion, _target.Id));
        Assert.Null(Validator().Validate(assertion, _source.Id));
        Assert.Null(Validator(enabled: false).Validate(assertion, _target.Id));

        _time.Advance(TimeSpan.FromMinutes(31));
        Assert.Null(Validator().Validate(assertion, _target.Id));
    }

    [Fact]
    public void Validator_RefusesTamperedOrForeignAssertions()
    {
        var assertion = Seal(_target.Id, TimeSpan.FromMinutes(30));
        var tampered = assertion[..^2] + (assertion[^2] == 'A' ? "B" : "A") + assertion[^1];
        var foreign = PlatformHandoffContract.AssertionPrefix + new DataProtectionPlatformHandoffAssertionProtector(
                new EphemeralDataProtectionProvider())
            .Protect(new PlatformHandoffAssertion(1, _target.Id, Email, _time.GetUtcNow(), _time.GetUtcNow().AddHours(1), "x"));

        Assert.Null(Validator().Validate(tampered, _target.Id));
        Assert.Null(Validator().Validate(foreign, _target.Id));
        Assert.Null(Validator().Validate("eyJhbGciOiJIUzI1NiJ9.e30.sig", _target.Id));
        Assert.Null(Validator().Validate(PlatformHandoffContract.AssertionPrefix + "not-base64!", _target.Id));
    }

    [Fact]
    public void Options_ClampLifetimes()
    {
        var options = new PlatformHandoffOptions { CodeLifetimeSeconds = 100_000, SessionLifetimeMinutes = 0 };

        Assert.Equal(TimeSpan.FromSeconds(300), options.CodeLifetime);
        Assert.Equal(TimeSpan.FromMinutes(5), options.SessionLifetime);
    }
}
