using System.Reflection;
using BaryoDev.Umbraco.Pwa.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Shouldly;

namespace BaryoDev.Umbraco.Pwa.Tests;

public class PwaIconPathTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("pwa-icons").FullName;

    public PwaIconPathTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "icons"));
        File.WriteAllText(Path.Combine(_root, "icons", "logo.png"), "x");
        File.WriteAllText(Path.Combine(_root, "a b.png"), "x");
    }

    public void Dispose() => Directory.Delete(_root, true);

    private async Task<bool> Found(string src)
    {
        var service = new PwaReadinessService(null!, null!, new Environment(new PhysicalFileProvider(_root)), null!, null!);
        var method = typeof(PwaReadinessService).GetMethod("Reachable", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var task = (Task<(bool Ok, string Detail)>)method.Invoke(service, [src, CancellationToken.None])!;
        return (await task).Ok;
    }

    [Fact]
    public async Task An_encoded_slash_does_not_name_a_folder()
    {
        (await Found("/icons%2Flogo.png")).ShouldBeFalse();
        (await Found("/icons%2flogo.png")).ShouldBeFalse();
        (await Found("/icons/logo.png")).ShouldBeTrue();
    }

    [Fact]
    public async Task An_encoded_space_still_resolves_to_the_file()
    {
        (await Found("/a%20b.png")).ShouldBeTrue();
        (await Found("/a%20b.png?v=1#x")).ShouldBeTrue();
    }

    private sealed class Environment(IFileProvider webRoot) : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "t";
        public IFileProvider ContentRootFileProvider { get; set; } = webRoot;
        public string ContentRootPath { get; set; } = "";
        public string EnvironmentName { get; set; } = "Test";
        public string WebRootPath { get; set; } = "";
        public IFileProvider WebRootFileProvider { get; set; } = webRoot;
    }
}
