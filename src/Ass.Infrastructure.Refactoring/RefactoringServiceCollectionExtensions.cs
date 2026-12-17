using Ass.Application.Abstractions;
using Ass.Infrastructure.Refactoring.Internal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Ass.Infrastructure.Refactoring;

public static class RefactoringServiceCollectionExtensions
{
    /// <summary>Registers IRefactoringService and ISyntaxEditor sharing one preview store. Requires IWorkspaceService and IWorkspaceRoot.</summary>
    public static IServiceCollection AddRefactoringInfrastructure(this IServiceCollection services)
    {
        services.TryAddSingleton<PreviewStore>(_ => new PreviewStore());
        services.TryAddSingleton<IPreviewStore>(sp => sp.GetRequiredService<PreviewStore>());
        services.TryAddSingleton<IRefactoringTurnReset>(sp => sp.GetRequiredService<PreviewStore>());
        services.TryAddSingleton<PreviewFactory>();
        services.TryAddSingleton<ChangeApplier>();
        services.TryAddSingleton<IRefactoringService, RefactoringService>();
        services.TryAddSingleton<ISyntaxEditor, SyntaxEditorService>();
        services.TryAddSingleton<ICodeGenerators, GeneratorService>();
        return services;
    }
}
