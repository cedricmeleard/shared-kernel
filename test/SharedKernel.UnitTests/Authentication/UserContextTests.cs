using System.Security.Claims;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SharedKernel.Authentication;
using SharedKernel.Authentication.Abstractions;
using Xunit;

namespace SharedKernel.UnitTests.Authentication;

public class UserContextTests
{
    private static IUserContext CreateUserContext(HttpContext? httpContext)
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder().Build();
        services.AddJwtAuthentication(configuration);

        using var provider = services.BuildServiceProvider();
        var accessor = provider.GetRequiredService<IHttpContextAccessor>();
        accessor.HttpContext = httpContext;

        using var scope = provider.CreateScope();
        return scope.ServiceProvider.GetRequiredService<IUserContext>();
    }

    [Fact]
    public void UserContext_Should_ReturnDefaults_WhenHttpContextIsNull()
    {
        // Arrange
        var userContext = CreateUserContext(null);

        // Assert
        userContext.UserId.Should().Be(Guid.Empty);
        userContext.Email.Should().BeEmpty();
        userContext.Roles.Should().BeEmpty();
        userContext.IsAuthenticated.Should().BeFalse();
    }

    [Fact]
    public void UserContext_Should_ReturnDefaults_WhenIdentityIsUnauthenticated()
    {
        // Arrange
        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity())
        };
        var userContext = CreateUserContext(httpContext);

        // Assert
        userContext.UserId.Should().Be(Guid.Empty);
        userContext.Email.Should().BeEmpty();
        userContext.Roles.Should().BeEmpty();
        userContext.IsAuthenticated.Should().BeFalse();
    }

    [Fact]
    public void UserContext_Should_ReadStandardClaimTypes_WhenAuthenticated()
    {
        // Arrange
        var expectedUserId = Guid.NewGuid();
        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, expectedUserId.ToString()),
            new Claim(ClaimTypes.Email, "alice@example.com"),
            new Claim(ClaimTypes.Role, "Admin"),
            new Claim(ClaimTypes.Role, "Editor")
        };
        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer"))
        };
        var userContext = CreateUserContext(httpContext);

        // Assert
        userContext.IsAuthenticated.Should().BeTrue();
        userContext.UserId.Should().Be(expectedUserId);
        userContext.Email.Should().Be("alice@example.com");
        userContext.Roles.Should().Equal("Admin", "Editor");
    }

    [Fact]
    public void UserContext_Should_FallbackToJwtSubAndEmailClaims()
    {
        // Arrange
        var expectedUserId = Guid.NewGuid();
        var claims = new[]
        {
            new Claim("sub", expectedUserId.ToString()),
            new Claim("email", "bob@example.com")
        };
        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer"))
        };
        var userContext = CreateUserContext(httpContext);

        // Assert
        userContext.IsAuthenticated.Should().BeTrue();
        userContext.UserId.Should().Be(expectedUserId);
        userContext.Email.Should().Be("bob@example.com");
        userContext.Roles.Should().BeEmpty();
    }

    [Fact]
    public void UserContext_Should_PreferStandardClaimsOverJwtFallbacks()
    {
        // Arrange
        var nameId = Guid.NewGuid();
        var subId = Guid.NewGuid();
        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, nameId.ToString()),
            new Claim("sub", subId.ToString()),
            new Claim(ClaimTypes.Email, "primary@example.com"),
            new Claim("email", "fallback@example.com")
        };
        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer"))
        };
        var userContext = CreateUserContext(httpContext);

        // Assert
        userContext.UserId.Should().Be(nameId);
        userContext.Email.Should().Be("primary@example.com");
    }

    [Fact]
    public void UserContext_Should_ReturnEmptyGuid_WhenUserIdClaimIsInvalidGuid()
    {
        // Arrange
        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, "not-a-guid")
        };
        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer"))
        };
        var userContext = CreateUserContext(httpContext);

        // Assert
        userContext.UserId.Should().Be(Guid.Empty);
    }
}
