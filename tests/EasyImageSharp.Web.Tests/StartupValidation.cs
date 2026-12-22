using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace EasyImageSharp.Web.Tests;

/// <summary>Runs the validation the generic host runs at start-up for <c>ValidateOnStart</c>.</summary>
internal static class StartupValidation
{
    public static void ValidateOnStartup(this IServiceProvider provider)
    {
#if NET11_0_OR_GREATER
        // .NET 11 replaced IStartupValidator with this interface.
        provider.GetRequiredService<IAsyncStartupValidator>().ValidateAsync(CancellationToken.None).GetAwaiter().GetResult();
#else
        provider.GetRequiredService<IStartupValidator>().Validate();
#endif
    }
}
