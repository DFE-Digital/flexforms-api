using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Enums;
using GovUK.Dfe.FlexForms.Domain.Common;
using GovUK.Dfe.FlexForms.Domain.Entities;
using GovUK.Dfe.FlexForms.Domain.Interfaces.Repositories;
using GovUK.Dfe.FlexForms.Domain.ValueObjects;
using GovUK.Dfe.FlexForms.Infrastructure.Database;
using GovUK.Dfe.FlexForms.Infrastructure.Repositories;
using MediatR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;
using ApplicationId = GovUK.Dfe.FlexForms.Domain.ValueObjects.ApplicationId;

namespace GovUK.Dfe.FlexForms.Api.Tests.Repositories;

public sealed class ApplicationRepositoryTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");

    public ApplicationRepositoryTests() => _connection.Open();

    public void Dispose() => _connection.Dispose();

    [Fact]
    public async Task AppendResponseVersionAsync_ReturnsSubmittedNotAllowed_WhenSubmittedAndNotAllowed()
    {
        await using var sp = CreateServiceProvider();
        var (appId, userId) = await SeedApplicationAsync(sp, ApplicationStatus.Submitted);

        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ExternalApplicationsContext>();
        var repo = new ApplicationRepository(db);
        var now = DateTime.UtcNow;
        var response = new ApplicationResponse(new ResponseId(Guid.NewGuid()), appId, "{\"after\":\"submit\"}", now, userId);
        var beforeCommitCalled = false;

        var result = await repo.AppendResponseVersionAsync(
            appId,
            response,
            now,
            userId,
            CancellationToken.None,
            (_, _) =>
            {
                beforeCommitCalled = true;
                return Task.CompletedTask;
            },
            allowSubmittedOrDeleted: false);

        Assert.Equal(AppendResponseOutcome.SubmittedNotAllowed, result.Outcome);
        Assert.False(beforeCommitCalled);

        await using var verifyScope = sp.CreateAsyncScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<ExternalApplicationsContext>();
        var stored = await verifyDb.Applications.AsNoTracking().SingleAsync(a => a.Id == appId);
        Assert.Equal(ApplicationStatus.Submitted, stored.Status);
        Assert.Equal(0, stored.SourceRevision);
        Assert.Empty(await verifyDb.ApplicationResponses.AsNoTracking().Where(r => r.ApplicationId == appId).ToListAsync());
    }

    [Fact]
    public async Task AppendResponseVersionAsync_AppendsAndPreservesSubmittedStatus_WhenSubmittedIsAllowed()
    {
        await using var sp = CreateServiceProvider();
        var (appId, userId) = await SeedApplicationAsync(sp, ApplicationStatus.Submitted);

        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ExternalApplicationsContext>();
        var repo = new ApplicationRepository(db);
        var now = DateTime.UtcNow;
        var response = new ApplicationResponse(new ResponseId(Guid.NewGuid()), appId, "{\"admin\":\"edit\"}", now, userId);

        var result = await repo.AppendResponseVersionAsync(
            appId,
            response,
            now,
            userId,
            CancellationToken.None,
            allowSubmittedOrDeleted: true);

        Assert.Equal(AppendResponseOutcome.Appended, result.Outcome);
        Assert.Equal("APP-TEST", result.ApplicationReference);
        Assert.NotNull(result.Response);

        await using var verifyScope = sp.CreateAsyncScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<ExternalApplicationsContext>();
        var stored = await verifyDb.Applications.AsNoTracking().SingleAsync(a => a.Id == appId);
        Assert.Equal(ApplicationStatus.Submitted, stored.Status);
        Assert.Equal(1, stored.SourceRevision);
        Assert.Single(await verifyDb.ApplicationResponses.AsNoTracking().Where(r => r.ApplicationId == appId).ToListAsync());
    }

    [Fact]
    public async Task AppendResponseVersionAsync_ReturnsDeleted_WhenApplicationIsDeletedAndNotAllowed()
    {
        await using var sp = CreateServiceProvider();
        var (appId, userId) = await SeedApplicationAsync(sp, ApplicationStatus.Deleted);

        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ExternalApplicationsContext>();
        var repo = new ApplicationRepository(db);
        var now = DateTime.UtcNow;
        var response = new ApplicationResponse(new ResponseId(Guid.NewGuid()), appId, "{\"after\":\"delete\"}", now, userId);

        var result = await repo.AppendResponseVersionAsync(
            appId,
            response,
            now,
            userId,
            CancellationToken.None,
            allowSubmittedOrDeleted: false);

        Assert.Equal(AppendResponseOutcome.Deleted, result.Outcome);

        await using var verifyScope = sp.CreateAsyncScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<ExternalApplicationsContext>();
        Assert.Empty(await verifyDb.ApplicationResponses.AsNoTracking().Where(r => r.ApplicationId == appId).ToListAsync());
    }

    [Fact]
    public async Task AppendResponseVersionAsync_AppendsAndPreservesDeletedStatus_WhenDeletedIsAllowed()
    {
        await using var sp = CreateServiceProvider();
        var (appId, userId) = await SeedApplicationAsync(sp, ApplicationStatus.Deleted);

        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ExternalApplicationsContext>();
        var repo = new ApplicationRepository(db);
        var now = DateTime.UtcNow;
        var response = new ApplicationResponse(new ResponseId(Guid.NewGuid()), appId, "{\"admin\":\"edit-deleted\"}", now, userId);

        var result = await repo.AppendResponseVersionAsync(
            appId,
            response,
            now,
            userId,
            CancellationToken.None,
            allowSubmittedOrDeleted: true);

        Assert.Equal(AppendResponseOutcome.Appended, result.Outcome);

        await using var verifyScope = sp.CreateAsyncScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<ExternalApplicationsContext>();
        var stored = await verifyDb.Applications.AsNoTracking().SingleAsync(a => a.Id == appId);
        Assert.Equal(ApplicationStatus.Deleted, stored.Status);
        Assert.Equal(2, stored.SourceRevision);
        Assert.Single(await verifyDb.ApplicationResponses.AsNoTracking().Where(r => r.ApplicationId == appId).ToListAsync());
    }

    [Fact]
    public async Task AppendResponseVersionAsync_ReturnsNotFound_WhenApplicationDoesNotExist()
    {
        await using var sp = CreateServiceProvider();
        await SeedSchemaOnlyAsync(sp);

        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ExternalApplicationsContext>();
        var repo = new ApplicationRepository(db);
        var appId = new ApplicationId(Guid.NewGuid());
        var userId = new UserId(Guid.NewGuid());
        var now = DateTime.UtcNow;
        var response = new ApplicationResponse(new ResponseId(Guid.NewGuid()), appId, "{}", now, userId);

        var result = await repo.AppendResponseVersionAsync(
            appId,
            response,
            now,
            userId,
            CancellationToken.None,
            allowSubmittedOrDeleted: false);

        Assert.Equal(AppendResponseOutcome.NotFound, result.Outcome);
    }

    [Fact]
    public async Task ExecuteWhileMutableAsync_RejectsSubmittedAndDeleted_WhenNotAllowed_AndSkipsMutation()
    {
        await using var sp = CreateServiceProvider();
        var (submittedId, _) = await SeedApplicationAsync(sp, ApplicationStatus.Submitted);

        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ExternalApplicationsContext>();
        var repo = new ApplicationRepository(db);
        var mutationRan = false;

        var result = await repo.ExecuteWhileMutableAsync(
            submittedId,
            allowSubmittedOrDeleted: false,
            _ =>
            {
                mutationRan = true;
                return Task.FromResult(true);
            },
            CancellationToken.None);

        Assert.Equal(ApplicationLifecycleOutcome.SubmittedNotAllowed, result.Outcome);
        Assert.False(mutationRan);
    }

    [Fact]
    public async Task ExecuteWhileMutableAsync_AllowsSubmittedAndDeleted_WhenAllowed_WithoutChangingStatusOrRevision()
    {
        await using var sp = CreateServiceProvider();
        var (submittedId, _) = await SeedApplicationAsync(sp, ApplicationStatus.Submitted);

        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ExternalApplicationsContext>();
        var repo = new ApplicationRepository(db);
        var mutationRan = false;

        var result = await repo.ExecuteWhileMutableAsync(
            submittedId,
            allowSubmittedOrDeleted: true,
            _ =>
            {
                mutationRan = true;
                return Task.FromResult("ok");
            },
            CancellationToken.None);

        Assert.Equal(ApplicationLifecycleOutcome.Succeeded, result.Outcome);
        Assert.Equal("ok", result.Value);
        Assert.True(mutationRan);

        await using var verifyScope = sp.CreateAsyncScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<ExternalApplicationsContext>();
        var stored = await verifyDb.Applications.AsNoTracking().SingleAsync(a => a.Id == submittedId);
        Assert.Equal(ApplicationStatus.Submitted, stored.Status);
        Assert.Equal(0, stored.SourceRevision);
    }

    [Fact]
    public async Task ExecuteWhileMutableAsync_DefersDomainEventsUntilTransactionCommit()
    {
        var mediator = Substitute.For<IMediator>();
        await using var sp = CreateServiceProvider(mediator);
        var (applicationId, userId) = await SeedApplicationAsync(sp, ApplicationStatus.InProgress);
        mediator.ClearReceivedCalls();

        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ExternalApplicationsContext>();
        var repo = new ApplicationRepository(db);

        var publishedInsideMutation = false;

        var result = await repo.ExecuteWhileMutableAsync(
            applicationId,
            allowSubmittedOrDeleted: false,
            async ct =>
            {
                var app = await db.Applications
                    .Include(a => a.TemplateVersion)
                    .SingleAsync(a => a.Id == applicationId, ct);
                app.Submit(DateTime.UtcNow, userId, "user@example.com", "Test User");
                await db.SaveChangesAsync(ct);

                // Must still be deferred while tx has not committed.
                publishedInsideMutation = mediator.ReceivedCalls().Any();
                return true;
            },
            CancellationToken.None);

        Assert.Equal(ApplicationLifecycleOutcome.Succeeded, result.Outcome);
        Assert.False(publishedInsideMutation);
        await mediator.Received(1).Publish(Arg.Any<IDomainEvent>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteWhileMutableAsync_DiscardsDomainEventsWhenMutationThrowsAfterSaveChanges()
    {
        var mediator = Substitute.For<IMediator>();
        await using var sp = CreateServiceProvider(mediator);
        var (applicationId, userId) = await SeedApplicationAsync(sp, ApplicationStatus.InProgress);
        mediator.ClearReceivedCalls();

        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ExternalApplicationsContext>();
        var repo = new ApplicationRepository(db);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            repo.ExecuteWhileMutableAsync<bool>(
                applicationId,
                allowSubmittedOrDeleted: false,
                async ct =>
                {
                    var app = await db.Applications
                        .Include(a => a.TemplateVersion)
                        .SingleAsync(a => a.Id == applicationId, ct);
                    app.Submit(DateTime.UtcNow, userId, "user@example.com", "Test User");
                    await db.SaveChangesAsync(ct);

                    throw new InvalidOperationException("Simulated failure before commit");
                },
                CancellationToken.None));

        await mediator.DidNotReceive().Publish(Arg.Any<IDomainEvent>(), Arg.Any<CancellationToken>());

        await using var verifyScope = sp.CreateAsyncScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<ExternalApplicationsContext>();
        var stored = await verifyDb.Applications.AsNoTracking().SingleAsync(a => a.Id == applicationId);
        Assert.Equal(ApplicationStatus.InProgress, stored.Status);
    }

    private ServiceProvider CreateServiceProvider(IMediator? mediator = null)
    {
        var services = new ServiceCollection()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
            .AddDbContext<ExternalApplicationsContext>(o => o.UseSqlite(_connection));

        if (mediator is not null)
            services.AddSingleton(mediator);

        return services.BuildServiceProvider();
    }

    private static async Task SeedSchemaOnlyAsync(ServiceProvider sp)
    {
        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ExternalApplicationsContext>();
        await db.Database.EnsureCreatedAsync();
    }

    private static async Task<(ApplicationId ApplicationId, UserId UserId)> SeedApplicationAsync(
        ServiceProvider sp,
        ApplicationStatus status)
    {
        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ExternalApplicationsContext>();
        await db.Database.EnsureCreatedAsync();

        var roleId = new RoleId(Guid.NewGuid());
        var userId = new UserId(Guid.NewGuid());
        var templateId = new TemplateId(Guid.NewGuid());
        var templateVersionId = new TemplateVersionId(Guid.NewGuid());
        var applicationId = new ApplicationId(Guid.NewGuid());
        var now = DateTime.UtcNow;

        db.Roles.Add(new Role(roleId, "User"));
        db.Users.Add(new User(userId, roleId, "Test User", "user@example.com", now, null, null, null));
        db.Templates.Add(new Template(templateId, "Test Template", now, userId));
        db.TemplateVersions.Add(new TemplateVersion(templateVersionId, templateId, "1.0.0", "{}", now, userId));

        var app = new Domain.Entities.Application(
            applicationId,
            "APP-TEST",
            templateVersionId,
            now,
            userId,
            status == ApplicationStatus.Deleted ? ApplicationStatus.InProgress : status);

        db.Applications.Add(app);
        await db.SaveChangesAsync();

        if (status == ApplicationStatus.Deleted)
        {
            var loaded = await db.Applications
                .Include(a => a.TemplateVersion)
                .SingleAsync(a => a.Id == applicationId);
            loaded.Delete(now, userId, "admin@example.com", "Admin");
            await db.SaveChangesAsync();
        }

        return (applicationId, userId);
    }
}
