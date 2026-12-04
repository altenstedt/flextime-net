using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;

namespace Flextime.Daemon;

public static class ApiHttpClient
{
    public static void AddApiHttpClient(
        this IServiceCollection services,
        string accessToken,
        DateTimeOffset expires,
        string refreshToken)
    {
        var options = new RefreshTokenDelegatingHandlerOptions
        {
            Scope = Constants.Scope,
            ClientId = Constants.ClientId,
            AccessToken = accessToken,
            Expires = expires,
            RefreshToken = refreshToken,
            WriteToStorage = true
        };
        
        services.AddSingleton(options);
        services.AddTransient<RefreshTokenDelegatingHandler>();

        services.AddHttpClient("TokenHttpClient", client =>
            {
                client.BaseAddress = Constants.TokenUri;
            })
            .AddStandardResilienceHandler();

        services.AddHttpClient("ApiHttpClient", client =>
            {
                client.BaseAddress = Constants.ApiUri;
            })
            .ConfigurePrimaryHttpMessageHandler<RefreshTokenDelegatingHandler>()
            .AddStandardResilienceHandler();
    }

    /// <summary>
    /// Registers <typeparamref name="T"/> as a singleton, and a
    /// <see cref="Lazy{T}"/> of it that makes it on first use.
    /// </summary>
    public static void AddLazySingleton<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors
                                    | DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] T>(
        this IServiceCollection services) where T : class
    {
        services.AddSingleton<T>();
        services.AddSingleton(provider => new Lazy<T>(provider.GetRequiredService<T>));
    }
}