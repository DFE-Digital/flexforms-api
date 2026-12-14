using AutoFixture.Xunit2;
using GovUK.Dfe.CoreLibs.Caching.Interfaces;
using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Enums;
using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Models.Response;
using GovUK.Dfe.CoreLibs.Testing.AutoFixture.Attributes;
using GovUK.Dfe.FlexForms.Application.Services;
using GovUK.Dfe.FlexForms.Application.Templates.Queries;
using GovUK.Dfe.FlexForms.Application.Tests.Helpers;
using GovUK.Dfe.FlexForms.Domain.Entities;
using GovUK.Dfe.FlexForms.Domain.Interfaces.Repositories;
using GovUK.Dfe.FlexForms.Domain.Services;
using GovUK.Dfe.FlexForms.Domain.ValueObjects;
using Microsoft.AspNetCore.Http;
using MockQueryable;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using System.Security.Claims;

namespace GovUK.Dfe.FlexForms.Application.Tests.QueryHandlers.Templates;

public class GetLatestTemplateSchemaQueryHandlerTests
{
    [Theory]
    [CustomAutoData]
    public async Task Handle_ShouldReturnSchema_WhenUserHasEmailAndPermission(
        Guid templateId,
        string emailName,
        [Frozen] IHttpContextAccessor httpContextAccessor,
        [Frozen] IEaRepository<TemplateVersion> versionRepo,
        [Frozen] IPermissionCheckerService permissionCheckerService,
        [Frozen] ICacheService<IRedisCacheType> cacheService)
    {
        // Arrange
        var email = $"{emailName}@example.com";
        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Email, email)], "TestAuth"))
        };
        httpContextAccessor.HttpContext.Returns(httpContext);

        var version = new TemplateVersion(
            new TemplateVersionId(Guid.NewGuid()),
            new TemplateId(templateId),
            "1.0",
            "{}",
            DateTime.UtcNow,
            new UserId(Guid.NewGuid()));
        versionRepo.Query().Returns(new List<TemplateVersion> { version }.AsQueryable().BuildMock());

        permissionCheckerService.HasPermission(ResourceType.Template, templateId.ToString(), AccessType.Read)
            .Returns(true);

        cacheService.GetOrAddAsync(Arg.Any<string>(), Arg.Any<Func<Task<Result<TemplateSchemaDto>>>>(), nameof(GetLatestTemplateSchemaQueryHandler))
            .Returns(call => call.Arg<Func<Task<Result<TemplateSchemaDto>>>>()());

        var handler = CreateHandler(httpContextAccessor, versionRepo, permissionCheckerService, cacheService);

        // Act
        var result = await handler.Handle(new GetLatestTemplateSchemaQuery(templateId), CancellationToken.None);

        // Assert
        Assert.True(result.IsSuccess);
        Assert.Equal(templateId, result.Value!.TemplateId);
        Assert.Equal(version.Id!.Value, result.Value.TemplateVersionId);
        Assert.Equal(version.VersionNumber, result.Value.VersionNumber);
        Assert.Equal(version.JsonSchema, result.Value.JsonSchema);
    }

    [Theory]
    [CustomAutoData]
    public async Task Handle_ShouldReturnSchema_WhenUserHasExternalIdAndPermission(
        Guid templateId,
        string externalId,
        [Frozen] IHttpContextAccessor httpContextAccessor,
        [Frozen] IEaRepository<TemplateVersion> versionRepo,
        [Frozen] IPermissionCheckerService permissionCheckerService,
        [Frozen] ICacheService<IRedisCacheType> cacheService)
    {
        // Arrange
        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("appid", externalId)], "TestAuth"))
        };
        httpContextAccessor.HttpContext.Returns(httpContext);

        var version = new TemplateVersion(
            new TemplateVersionId(Guid.NewGuid()),
            new TemplateId(templateId),
            "2.0",
            "{\"pages\":[]}",
            DateTime.UtcNow,
            new UserId(Guid.NewGuid()));
        versionRepo.Query().Returns(new List<TemplateVersion> { version }.AsQueryable().BuildMock());

        permissionCheckerService.HasPermission(ResourceType.Template, templateId.ToString(), AccessType.Read)
            .Returns(true);

        cacheService.GetOrAddAsync(Arg.Any<string>(), Arg.Any<Func<Task<Result<TemplateSchemaDto>>>>(), nameof(GetLatestTemplateSchemaQueryHandler))
            .Returns(call => call.Arg<Func<Task<Result<TemplateSchemaDto>>>>()());

        var handler = CreateHandler(httpContextAccessor, versionRepo, permissionCheckerService, cacheService);

        // Act
        var result = await handler.Handle(new GetLatestTemplateSchemaQuery(templateId), CancellationToken.None);

        // Assert
        Assert.True(result.IsSuccess);
        Assert.Equal(templateId, result.Value!.TemplateId);
        Assert.Equal(version.Id!.Value, result.Value.TemplateVersionId);
    }

    [Theory]
    [CustomAutoData]
    public async Task Handle_ShouldReturnFailure_WhenNotAuthenticated(
        Guid templateId,
        [Frozen] IHttpContextAccessor httpContextAccessor,
        [Frozen] IEaRepository<TemplateVersion> versionRepo,
        [Frozen] IPermissionCheckerService permissionCheckerService,
        [Frozen] ICacheService<IRedisCacheType> cacheService)
    {
        // Arrange
        httpContextAccessor.HttpContext.Returns(new DefaultHttpContext());
        var handler = CreateHandler(httpContextAccessor, versionRepo, permissionCheckerService, cacheService);

        // Act
        var result = await handler.Handle(new GetLatestTemplateSchemaQuery(templateId), CancellationToken.None);

        // Assert
        Assert.False(result.IsSuccess);
        Assert.Equal("Not authenticated", result.Error);
    }

    [Theory]
    [CustomAutoData]
    public async Task Handle_ShouldReturnFailure_WhenNoUserIdentifier(
        Guid templateId,
        [Frozen] IHttpContextAccessor httpContextAccessor,
        [Frozen] IEaRepository<TemplateVersion> versionRepo,
        [Frozen] IPermissionCheckerService permissionCheckerService,
        [Frozen] ICacheService<IRedisCacheType> cacheService)
    {
        // Arrange
        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(Array.Empty<Claim>(), "TestAuth"))
        };
        httpContextAccessor.HttpContext.Returns(httpContext);

        var handler = CreateHandler(httpContextAccessor, versionRepo, permissionCheckerService, cacheService);

        // Act
        var result = await handler.Handle(new GetLatestTemplateSchemaQuery(templateId), CancellationToken.None);

        // Assert
        Assert.False(result.IsSuccess);
        Assert.Equal("No user identifier", result.Error);
    }

    [Theory]
    [CustomAutoData]
    public async Task Handle_ShouldReturnFailure_WhenUserDoesNotHavePermission(
        Guid templateId,
        string email,
        [Frozen] IHttpContextAccessor httpContextAccessor,
        [Frozen] IEaRepository<TemplateVersion> versionRepo,
        [Frozen] IPermissionCheckerService permissionCheckerService,
        [Frozen] ICacheService<IRedisCacheType> cacheService)
    {
        // Arrange
        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Email, email)], "TestAuth"))
        };
        httpContextAccessor.HttpContext.Returns(httpContext);

        permissionCheckerService.HasPermission(ResourceType.Template, templateId.ToString(), AccessType.Read)
            .Returns(false);

        var handler = CreateHandler(httpContextAccessor, versionRepo, permissionCheckerService, cacheService);

        // Act
        var result = await handler.Handle(new GetLatestTemplateSchemaQuery(templateId), CancellationToken.None);

        // Assert
        Assert.False(result.IsSuccess);
        Assert.Equal("User does not have permission to read this template", result.Error);
        await cacheService.DidNotReceiveWithAnyArgs().GetOrAddAsync<Result<TemplateSchemaDto>>(default!, default!, default!);
    }

    [Theory]
    [CustomAutoData]
    public async Task Handle_ShouldReturnFromCache(
        Guid templateId,
        string email,
        TemplateSchemaDto templateSchema,
        [Frozen] IHttpContextAccessor httpContextAccessor,
        [Frozen] IEaRepository<TemplateVersion> versionRepo,
        [Frozen] IPermissionCheckerService permissionCheckerService,
        [Frozen] ICacheService<IRedisCacheType> cacheService)
    {
        // Arrange
        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Email, email)], "TestAuth"))
        };
        httpContextAccessor.HttpContext.Returns(httpContext);

        permissionCheckerService.HasPermission(ResourceType.Template, templateId.ToString(), AccessType.Read)
            .Returns(true);

        cacheService.GetOrAddAsync(Arg.Any<string>(), Arg.Any<Func<Task<Result<TemplateSchemaDto>>>>(), nameof(GetLatestTemplateSchemaQueryHandler))
            .Returns(Result<TemplateSchemaDto>.Success(templateSchema));

        var handler = CreateHandler(httpContextAccessor, versionRepo, permissionCheckerService, cacheService);

        // Act
        var result = await handler.Handle(new GetLatestTemplateSchemaQuery(templateId), CancellationToken.None);

        // Assert
        Assert.True(result.IsSuccess);
        Assert.Equal(templateSchema, result.Value);
        versionRepo.DidNotReceive().Query();
    }

    [Theory]
    [CustomAutoData]
    public async Task Handle_ShouldReturnFailure_WhenCacheThrows(
        Guid templateId,
        string email,
        [Frozen] IHttpContextAccessor httpContextAccessor,
        [Frozen] IEaRepository<TemplateVersion> versionRepo,
        [Frozen] IPermissionCheckerService permissionCheckerService,
        [Frozen] ICacheService<IRedisCacheType> cacheService)
    {
        // Arrange
        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Email, email)], "TestAuth"))
        };
        httpContextAccessor.HttpContext.Returns(httpContext);

        permissionCheckerService.HasPermission(ResourceType.Template, templateId.ToString(), AccessType.Read)
            .Returns(true);

        cacheService.GetOrAddAsync(Arg.Any<string>(), Arg.Any<Func<Task<Result<TemplateSchemaDto>>>>(), Arg.Any<string>())
            .Throws(new Exception("Boom"));

        var handler = CreateHandler(httpContextAccessor, versionRepo, permissionCheckerService, cacheService);

        // Act
        var result = await handler.Handle(new GetLatestTemplateSchemaQuery(templateId), CancellationToken.None);

        // Assert
        Assert.False(result.IsSuccess);
        Assert.Contains("Boom", result.Error);
    }

    private static GetLatestTemplateSchemaQueryHandler CreateHandler(
        IHttpContextAccessor httpContextAccessor,
        IEaRepository<TemplateVersion> versionRepo,
        IPermissionCheckerService permissionCheckerService,
        ICacheService<IRedisCacheType> cacheService)
    {
        var tenantTemplateResolver = Substitute.For<ITenantTemplateResolver>();
        tenantTemplateResolver.IsTemplateInCurrentTenantAsync(Arg.Any<TemplateId>(), Arg.Any<CancellationToken>())
            .Returns(true);

        return new GetLatestTemplateSchemaQueryHandler(
            httpContextAccessor,
            versionRepo,
            permissionCheckerService,
            tenantTemplateResolver,
            cacheService,
            ApplicationListingTestHelper.EnsureTenant());
    }
}
