using Pulsas.PacketProcessing.Contracts.Ingestion;
using Xunit;

namespace Pulsas.PacketProcessing.Tests;

public class OperationContractTests
{
    [Fact]
    public void Asynchronous_manager_operations_require_a_final_cancellation_token()
    {
        var violations = typeof(IReportIngestionManager)
            .Assembly.GetExportedTypes()
            .Where(type =>
                type.IsInterface && type.Name.EndsWith("Manager", StringComparison.Ordinal)
            )
            .SelectMany(type => type.GetMethods())
            .Where(method =>
                typeof(Task).IsAssignableFrom(method.ReturnType)
                || method.ReturnType == typeof(ValueTask)
                || (
                    method.ReturnType.IsGenericType
                    && method.ReturnType.GetGenericTypeDefinition() == typeof(ValueTask<>)
                )
            )
            .Where(method =>
                method.GetParameters().LastOrDefault()
                    is not { ParameterType: var type, Name: "cancellationToken", IsOptional: false }
                || type != typeof(CancellationToken)
            )
            .Select(method => $"{method.DeclaringType!.Name}.{method.Name}");

        Assert.Empty(violations);
    }
}
