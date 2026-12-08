using System.Security.Claims;
using AutoFixture.Xunit2;
using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Enums;
using GovUK.Dfe.FlexForms.Api.Security;
using GovUK.Dfe.FlexForms.Application.Services;
using GovUK.Dfe.FlexForms.Domain.Entities;
using GovUK.Dfe.FlexForms.Domain.Interfaces.Repositories;
using GovUK.Dfe.FlexForms.Domain.ValueObjects;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using MockQueryable.NSubstitute;
using NSubstitute;
using Xunit;

namespace GovUK.Dfe.FlexForms.Api.Tests.Security.ClaimProviders;

public class TemplatePermissionsClaimProviderTests
{
    private static TemplatePermissionsClaimProvider CreateProvider(
        ILogger<TemplatePermissionsClaimProvider> logger,
        IEaRepository<User> userRepo,
        ITenantPermissionFilter? tenantPermissionFilter = null)
    {
        if (tenantPermissionFilter is null)
        {
            tenantPermissionFilter = Substitute.For<ITenantPermissionFilter>();
            tenantPermissionFilter
                .FilterToCurrentTenantAsync(Arg.Any<IEnumerable<Permission>>(), Arg.Any<CancellationToken>())
                .Returns(ci => ci.ArgAt<IEnumerable<Permission>>(0).ToList());
        }

        return new(logger, userRepo, Substitute.For<IHttpContextAccessor>(), tenantPermissionFilter);
    }

    [Fact]
    public async Task GetClaimsAsync_ShouldReturnClaims_WhenAzpPresentWithoutAppid()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(JwtRegisteredClaimNames.Iss, "https://login.microsoftonline.com/abc/v2.0"),
            new Claim("azp", "cid"),
            new Claim("idtyp", "app")
        ]));
        var userRepo = Substitute.For<IEaRepository<User>>();

        var userId = new UserId(Guid.NewGuid());
        var roleId = new RoleId(Guid.NewGuid());
        var templatePermission = new Permission(
            new PermissionId(Guid.NewGuid()),
            userId,
            applicationId: null,
            Guid.NewGuid().ToString(),
            ResourceType.Template,
            AccessType.Read,
            DateTime.UtcNow,
            userId);

        var user = new User(
            id: userId,
            roleId: roleId,
            name: "Test User",
            email: "test@example.com",
            createdOn: DateTime.UtcNow,
            createdBy: null,
            lastModifiedOn: null,
            lastModifiedBy: null,
            externalProviderId: "cid",
            initialPermissions: [templatePermission]);
        ReturnsUsers(userRepo, user);

        var logger = Substitute.For<ILogger<TemplatePermissionsClaimProvider>>();
        var provider = CreateProvider(logger, userRepo);

        var result = (await provider.GetClaimsAsync(principal)).ToList();

        Assert.Single(result);
        Assert.StartsWith("Template:", result[0].Value);
    }

    [Fact]
    public async Task GetClaimsAsync_ShouldReturnEmpty_WhenIssuerInvalid()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(JwtRegisteredClaimNames.Iss, "https://example.com"),
            new Claim("appid", "cid")
        ]));
        var logger = Substitute.For<ILogger<TemplatePermissionsClaimProvider>>();
        var userRepo = Substitute.For<IEaRepository<User>>();

        var provider = CreateProvider(logger, userRepo);

        var result = await provider.GetClaimsAsync(principal);

        Assert.Empty(result);
        userRepo.DidNotReceive().Query();
    }

    [Fact]
    public async Task GetClaimsAsync_ShouldReturnEmpty_WhenInteractiveTokenHasEmail()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(JwtRegisteredClaimNames.Iss, "https://sts.windows.net/abc"),
            new Claim("appid", "cid"),
            new Claim(ClaimTypes.Email, "user@example.com")
        ]));
        var logger = Substitute.For<ILogger<TemplatePermissionsClaimProvider>>();
        var userRepo = Substitute.For<IEaRepository<User>>();

        var provider = CreateProvider(logger, userRepo);

        var result = await provider.GetClaimsAsync(principal);

        Assert.Empty(result);
        userRepo.DidNotReceive().Query();
    }

    [Fact]
    public async Task GetClaimsAsync_ShouldReturnEmpty_WhenAppIdMissing()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim(JwtRegisteredClaimNames.Iss, "https://sts.windows.net/abc")
        }));
        var userRepo = Substitute.For<IEaRepository<User>>();

        var logger = Substitute.For<ILogger<TemplatePermissionsClaimProvider>>();
        var provider = CreateProvider(logger, userRepo);

        var result = await provider.GetClaimsAsync(principal);

        Assert.Empty(result);
    }

    [Fact]
    public async Task GetClaimsAsync_ShouldReturnEmpty_WhenUserNotFound()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim(JwtRegisteredClaimNames.Iss, "https://sts.windows.net/abc"),
            new Claim("appid", "cid")
        }));
        var userRepo = Substitute.For<IEaRepository<User>>();

        ReturnsUsers(userRepo);

        var logger = Substitute.For<ILogger<TemplatePermissionsClaimProvider>>();
        var provider = CreateProvider(logger, userRepo);

        var result = await provider.GetClaimsAsync(principal);

        Assert.Empty(result);
    }

    [Fact]
    public async Task GetClaimsAsync_ShouldReturnEmpty_WhenNoPermissions()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim(JwtRegisteredClaimNames.Iss, "https://sts.windows.net/abc"),
            new Claim("appid", "cid")
        }));
        var userRepo = Substitute.For<IEaRepository<User>>();

        var userId = new UserId(Guid.NewGuid());
        var roleId = new RoleId(Guid.NewGuid());
        var user = new User(
            id: userId,
            roleId: roleId,
            name: "Test User",
            email: "test@example.com",
            createdOn: DateTime.UtcNow,
            createdBy: null,
            lastModifiedOn: null,
            lastModifiedBy: null,
            externalProviderId: "cid");
        ReturnsUsers(userRepo, user);

        var logger = Substitute.For<ILogger<TemplatePermissionsClaimProvider>>();
        var provider = CreateProvider(logger, userRepo);

        var result = await provider.GetClaimsAsync(principal);

        Assert.Empty(result);
    }

    [Theory, AutoData]
    public async Task GetClaimsAsync_ShouldReturnClaims_WhenPermissionsReturned(Guid templateId)
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim(JwtRegisteredClaimNames.Iss, "https://sts.windows.net/abc"),
            new Claim("appid", "cid")
        }));
        var userRepo = Substitute.For<IEaRepository<User>>();

        var userId = new UserId(Guid.NewGuid());
        var roleId = new RoleId(Guid.NewGuid());
        var templatePermission = new Permission(
            new PermissionId(Guid.NewGuid()),
            userId,
            applicationId: null,
            templateId.ToString(),
            ResourceType.Template,
            AccessType.Read,
            DateTime.UtcNow,
            userId);

        var user = new User(
            id: userId,
            roleId: roleId,
            name: "Test User",
            email: "test@example.com",
            createdOn: DateTime.UtcNow,
            createdBy: null,
            lastModifiedOn: null,
            lastModifiedBy: null,
            externalProviderId: "cid",
            initialPermissions: [templatePermission]);
        ReturnsUsers(userRepo, user);

        var logger = Substitute.For<ILogger<TemplatePermissionsClaimProvider>>();
        var provider = CreateProvider(logger, userRepo);

        var result = (await provider.GetClaimsAsync(principal)).ToList();

        Assert.Single(result);
        Assert.Equal("permission", result[0].Type);
        Assert.Equal($"Template:{templateId}:Read", result[0].Value);
    }

    private static void ReturnsUsers(IEaRepository<User> userRepo, params User[] users)
    {
        var dbSet = users.AsQueryable().BuildMockDbSet();
        userRepo.Query().Returns(dbSet);
    }
}
