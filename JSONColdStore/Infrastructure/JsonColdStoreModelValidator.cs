using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;

namespace JSONColdStore.Infrastructure;

internal sealed class JsonColdStoreModelValidator(ModelValidatorDependencies dependencies)
    : ModelValidator(dependencies)
{
    public override void Validate(IModel model, IDiagnosticsLogger<DbLoggerCategory.Model.Validation> logger)
    {
        base.Validate(model, logger);
        JsonColdStoreConverterCheck.CheckOnce(model);
    }
}

/// <summary>
/// A model given to UseModel (a compiled model) is not validated, so it is checked when it is prepared for use.
/// </summary>
internal sealed class JsonColdStoreModelRuntimeInitializer(ModelRuntimeInitializerDependencies dependencies)
    : ModelRuntimeInitializer(dependencies)
{
    public override IModel Initialize(
        IModel model,
        bool designTime = true,
        IDiagnosticsLogger<DbLoggerCategory.Model.Validation>? validationLogger = null)
    {
        var initialized = base.Initialize(model, designTime, validationLogger);
        if (validationLogger is null && !designTime)
            JsonColdStoreConverterCheck.CheckOnce(initialized);

        return initialized;
    }
}
