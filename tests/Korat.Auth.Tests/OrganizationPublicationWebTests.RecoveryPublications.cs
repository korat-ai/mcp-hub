using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private static OrganizationPublications RecoveryPublications(IDbContextFactory<KoratDbContext> databases,
        TimeProvider clock) =>
        new(databases, new EfOrganizationSharing(databases, clock), clock,
            new AuditLogger(databases, new HttpContextAccessor(), new ConfigurationBuilder().Build(),
                NullLogger<AuditLogger>.Instance, NullLoggerFactory.Instance));
}
