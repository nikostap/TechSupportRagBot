using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.FileProviders;
using TechSupportRagBot.Services;

namespace TechSupportRagBot.Tests;

public sealed class LoginCaptchaPolicyTests
{
    [Theory]
    [InlineData("localhost", "127.0.0.1", false)]
    [InlineData("127.0.0.1", "::1", false)]
    [InlineData("[::1]", "127.0.0.1", false)]
    [InlineData("support.classeng.com", "127.0.0.1", true)]
    [InlineData("localhost", "203.0.113.5", true)]
    [InlineData("support.classeng.com", "203.0.113.5", true)]
    public void RequiresCaptchaExceptForDirectLoopbackRequests(string host, string remoteIp, bool expected)
    {
        var context = new DefaultHttpContext();
        context.Request.Host = new HostString(host);
        context.Connection.RemoteIpAddress = IPAddress.Parse(remoteIp);

        Assert.Equal(expected, LoginCaptchaPolicy.IsRequired(context));
    }

    [Fact]
    public void DevelopmentContainerMayUseLocalhostWithoutCaptcha()
    {
        var context = new DefaultHttpContext();
        context.Request.Host = new HostString("127.0.0.1", 15028);
        context.Connection.RemoteIpAddress = IPAddress.Parse("172.18.0.1");
        context.RequestServices = new ServiceCollection()
            .AddSingleton<IHostEnvironment>(new TestHostEnvironment()).BuildServiceProvider();

        Assert.False(LoginCaptchaPolicy.IsRequired(context));
        context.Request.Host = new HostString("support.classeng.com");
        Assert.True(LoginCaptchaPolicy.IsRequired(context));
    }

    private sealed class TestHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "Tests";
        public string ContentRootPath { get; set; } = ".";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
