using Microsoft.Extensions.DependencyInjection;

namespace octo_fiesta.Services.Subsonic;

public static class FlacoraCatalogRegistration
{
    /// <summary>Decorate the final configured provider, preserving it for playlist sync discovery.</summary>
    public static void AddCatalog(IServiceCollection services, IConfiguration configuration)
    {
        if (string.IsNullOrWhiteSpace(configuration["Flacora:Url"])) return;

        var primaryDescriptor = services.Last(s => s.ServiceType == typeof(IMusicMetadataService));
        var primaryType = primaryDescriptor.ImplementationType;
        var primaryInstance = primaryDescriptor.ImplementationInstance;
        var primaryFactory = primaryDescriptor.ImplementationFactory;
        services.Remove(primaryDescriptor);

        // Re-register primary preserving its registration kind (type or instance) so it stays discoverable
        if (primaryType != null)
        {
            services.AddSingleton(primaryType);
            services.AddSingleton<IMusicMetadataService>(sp => (IMusicMetadataService)sp.GetRequiredService(primaryType));
        }
        else if (primaryInstance != null)
        {
            services.AddSingleton(primaryInstance);
            services.AddSingleton<IMusicMetadataService>(sp => (IMusicMetadataService)primaryInstance);
        }
        else if (primaryFactory != null)
        {
            services.AddSingleton(primaryFactory);
        }
        else
        {
            throw new InvalidOperationException("Primary IMusicMetadataService must have a concrete registration to add Flacora catalog");
        }

        // Register catalog metadata service as concrete type only (not as IMusicMetadataService)
        services.AddSingleton<FlacoraCatalogMetadataService>();

        // Register composite service last so single IMusicMetadataService consumers get the catalog wrapper
        services.AddSingleton<IMusicMetadataService>(sp =>
        {
            var primary = primaryType != null
                ? (IMusicMetadataService)sp.GetRequiredService(primaryType)
                : (IMusicMetadataService)primaryInstance!;
            return new FlacoraCatalogMetadataService(
                primary,
                sp.GetRequiredService<FlacoraClient>(),
                sp.GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>());
        });
    }
}
