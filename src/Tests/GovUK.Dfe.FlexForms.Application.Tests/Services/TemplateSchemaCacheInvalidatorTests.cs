using GovUK.Dfe.CoreLibs.Caching.Helpers;
using GovUK.Dfe.CoreLibs.Caching.Interfaces;
using GovUK.Dfe.FlexForms.Application.Common;
using GovUK.Dfe.FlexForms.Application.Services;
using GovUK.Dfe.FlexForms.Domain.Tenancy;
using Microsoft.Extensions.Configuration;
using NSubstitute;

namespace GovUK.Dfe.FlexForms.Application.Tests.Services;

public class TemplateSchemaCacheInvalidatorTests
{
    [Fact]
    public async Task InvalidateForTemplateAsync_RemovesTenantScopedSchemaPattern()
    {
        var tenantId = Guid.NewGuid();
        var templateId = Guid.NewGuid();
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var tenant = new TenantConfiguration(tenantId, "Test", config, Array.Empty<string>());
        var tenantAccessor = Substitute.For<ITenantContextAccessor>();
        tenantAccessor.CurrentTenant.Returns(tenant);
        var cacheService = Substitute.For<ICacheService<IRedisCacheType>>();

        var invalidator = new TemplateSchemaCacheInvalidator(cacheService, tenantAccessor);

        await invalidator.InvalidateForTemplateAsync(templateId);

        var expectedKey = TenantCacheKeyHelper.CreateTenantScopedKey(
            tenantAccessor,
            $"TemplateSchema_Latest_{CacheKeyHelper.GenerateHashedCacheKey(templateId.ToString())}");

        cacheService.Received(1).Remove(expectedKey);
    }

    [Fact]
    public async Task InvalidateForTemplateAsync_IgnoresEmptyTemplateId()
    {
        var cacheService = Substitute.For<ICacheService<IRedisCacheType>>();
        var invalidator = new TemplateSchemaCacheInvalidator(
            cacheService,
            Substitute.For<ITenantContextAccessor>());

        await invalidator.InvalidateForTemplateAsync(Guid.Empty);

        cacheService.DidNotReceive().Remove(Arg.Any<string>());
    }
}
