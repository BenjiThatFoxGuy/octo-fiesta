using Microsoft.Extensions.DependencyInjection;

namespace octo_fiesta.Services.Subsonic;

public static class FlacoraCatalogRegistration
{
    /// <summary>Decorate the final configured provider, including composite providers.</summary>
    public static void AddCatalog(IServiceCollection services, IConfiguration configuration)
    {
        if (string.IsNullOrWhiteSpace(configuration["Flacora:Url"])) return;
        var primary = services.Last(s => s.ServiceType == typeof(IMusicMetadataService));
        services.Remove(primary);
        services.AddSingleton<IMusicMetadataService>(sp => new FlacoraCatalogMetadataService(
            (IMusicMetadataService)(primary.ImplementationInstance
                ?? primary.ImplementationFactory?.Invoke(sp)
                ?? ActivatorUtilities.CreateInstance(sp, primary.ImplementationType!)),
            sp.GetRequiredService<FlacoraClient>(), sp.GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>()));
    }
}
