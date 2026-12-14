using GovUK.Dfe.CoreLibs.Caching.Interfaces;
using GovUK.Dfe.FlexForms.Application.Common;
using GovUK.Dfe.FlexForms.Application.Services;
using GovUK.Dfe.FlexForms.Domain.Entities;
using GovUK.Dfe.FlexForms.Domain.Interfaces.Repositories;
using GovUK.Dfe.FlexForms.Domain.Tenancy;
using GovUK.Dfe.FlexForms.Domain.ValueObjects;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using MockQueryable.NSubstitute;
using NSubstitute;

namespace GovUK.Dfe.FlexForms.Application.Tests.Services;

public class CachedTenantTemplateCatalogueTests
{
    private static readonly Guid TenantId = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid TemplateGuid = Guid.Parse("a0000000-0000-4000-8000-000000000001");

    [Fact]
    public async Task GetTemplateIdsAsync_ReturnsCachedTemplateIds_WithoutQueryingInnerRepository()
    {
        var templateRepo = Substitute.For<IEaRepository<Template>>();
        var tenantAccessor = CreateTenantAccessor();
        var inner = new TenantTemplateCatalogue(templateRepo, tenantAccessor, NullLogger<TenantTemplateCatalogue>.Instance);

        var cache = Substitute.For<ICacheService<IRedisCacheType>>();
        var expectedKey = TenantCacheKeyHelper.CreateTenantScopedKey(tenantAccessor, CachedTenantTemplateCatalogue.CacheKeySuffix);
        cache.GetOrAddAsync(expectedKey, Arg.Any<Func<Task<List<Guid>>>>(), nameof(CachedTenantTemplateCatalogue))
            .Returns(new List<Guid> { TemplateGuid });

        var decorator = new CachedTenantTemplateCatalogue(inner, cache, tenantAccessor);

        var result = await decorator.GetTemplateIdsAsync();

        Assert.Single(result);
        Assert.Equal(TemplateGuid, result[0].Value);
        templateRepo.DidNotReceive().Query();
    }

    [Fact]
    public async Task GetTemplateIdsAsync_PopulatesCacheFromInnerCatalogue_OnCacheMiss()
    {
        var templateRepo = Substitute.For<IEaRepository<Template>>();
        var templates = new List<Template>
        {
            new(new TemplateId(TemplateGuid), "Form A", DateTime.UtcNow, new UserId(Guid.NewGuid()), tenantId: TenantId)
        }.BuildMockDbSet();
        templateRepo.Query().Returns(templates);

        var tenantAccessor = CreateTenantAccessor();
        var inner = new TenantTemplateCatalogue(templateRepo, tenantAccessor, NullLogger<TenantTemplateCatalogue>.Instance);

        var cache = Substitute.For<ICacheService<IRedisCacheType>>();
        cache.GetOrAddAsync(Arg.Any<string>(), Arg.Any<Func<Task<List<Guid>>>>(), nameof(CachedTenantTemplateCatalogue))
            .Returns(call => call.Arg<Func<Task<List<Guid>>>>()());

        var decorator = new CachedTenantTemplateCatalogue(inner, cache, tenantAccessor);

        var result = await decorator.GetTemplateIdsAsync();

        Assert.Single(result);
        Assert.Equal(TemplateGuid, result[0].Value);
    }

    [Fact]
    public void InvalidateForCurrentTenant_RemovesTenantScopedCatalogueKey()
    {
        var tenantAccessor = CreateTenantAccessor();
        var cache = Substitute.For<ICacheService<IRedisCacheType>>();
        var invalidator = new TenantTemplateCatalogueCacheInvalidator(cache, tenantAccessor);

        invalidator.InvalidateForCurrentTenant();

        var expectedKey = TenantCacheKeyHelper.CreateTenantScopedKey(tenantAccessor, CachedTenantTemplateCatalogue.CacheKeySuffix);
        cache.Received(1).Remove(expectedKey);
    }

    private static ITenantContextAccessor CreateTenantAccessor()
    {
        var accessor = Substitute.For<ITenantContextAccessor>();
        accessor.CurrentTenant.Returns(new TenantConfiguration(
            TenantId,
            "TestTenant",
            new ConfigurationBuilder().Build(),
            []));
        return accessor;
    }
}
