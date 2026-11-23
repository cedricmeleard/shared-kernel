using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SharedKernel.Authentication;
using SharedKernel.Authentication.Abstractions;
using KernelAuthenticationOptions = SharedKernel.Authentication.Options.AuthenticationOptions;
using Xunit;

namespace SharedKernel.UnitTests.Authentication;

public class AuthenticationDependencyInjectionTests
{
    [Fact]
    public void AuthenticationOptions_Should_HaveExpectedDefaults()
    {
        // Act
        var options = new KernelAuthenticationOptions();

        // Assert
        KernelAuthenticationOptions.SectionName.Should().Be("Authentication");
        options.Authority.Should().BeEmpty();
        options.Audience.Should().BeEmpty();
        options.RequireHttpsMetadata.Should().BeTrue();
        options.MetadataAddress.Should().BeEmpty();
    }

    [Fact]
    public void AddJwtAuthentication_Should_RegisterServices_AndConfigureJwtBearerOptionsWithMetadataAddress()
    {
        // Arrange
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Authentication:Authority"] = "https://auth.example.com",
                ["Authentication:Audience"] = "api://shared-kernel",
                ["Authentication:RequireHttpsMetadata"] = "false",
                ["Authentication:MetadataAddress"] = "https://custom.example.com/metadata"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();

        // Act
        var returned = services.AddJwtAuthentication(configuration);
        using var provider = services.BuildServiceProvider();

        // Assert
        returned.Should().BeSameAs(services);
        provider.GetService<IHttpContextAccessor>().Should().NotBeNull();
        provider.GetService<IAuthenticationService>().Should().NotBeNull();
        provider.GetService<IAuthorizationService>().Should().NotBeNull();

        using (var scope = provider.CreateScope())
        {
            scope.ServiceProvider.GetService<IUserContext>().Should().NotBeNull();
        }

        var authOptions = provider.GetRequiredService<IOptions<KernelAuthenticationOptions>>().Value;
        authOptions.Authority.Should().Be("https://auth.example.com");
        authOptions.Audience.Should().Be("api://shared-kernel");
        authOptions.RequireHttpsMetadata.Should().BeFalse();
        authOptions.MetadataAddress.Should().Be("https://custom.example.com/metadata");

        var jwtOptions = provider.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>()
            .Get(JwtBearerDefaults.AuthenticationScheme);
        jwtOptions.Authority.Should().Be("https://auth.example.com");
        jwtOptions.Audience.Should().Be("api://shared-kernel");
        jwtOptions.RequireHttpsMetadata.Should().BeFalse();
        jwtOptions.MetadataAddress.Should().Be("https://custom.example.com/metadata");
    }

    [Fact]
    public void AddJwtAuthentication_Should_NotSetMetadataAddress_WhenBlank()
    {
        // Arrange
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Authentication:Authority"] = "https://auth.example.com",
                ["Authentication:Audience"] = "api://shared-kernel",
                ["Authentication:MetadataAddress"] = "   "
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddJwtAuthentication(configuration);

        using var provider = services.BuildServiceProvider();

        // Act
        var jwtOptions = provider.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>()
            .Get(JwtBearerDefaults.AuthenticationScheme);

        // Assert
        jwtOptions.Authority.Should().Be("https://auth.example.com");
        jwtOptions.Audience.Should().Be("api://shared-kernel");
        jwtOptions.RequireHttpsMetadata.Should().BeTrue();
        jwtOptions.MetadataAddress.Should().Be("https://auth.example.com/.well-known/openid-configuration");
    }
}
