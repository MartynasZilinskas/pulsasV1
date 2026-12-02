using HotChocolate.AspNetCore;
using HotChocolate.Execution;

namespace Pulsas.Gateway.ApiService;

internal class QueryOnlyHttpInterceptor : DefaultHttpRequestInterceptor
{
    public override async ValueTask OnCreateAsync(
        HttpContext context,
        IRequestExecutor executor,
        OperationRequestBuilder requestBuilder,
        CancellationToken cancellationToken
    )
    {
        await base.OnCreateAsync(context, executor, requestBuilder, cancellationToken);
        requestBuilder.SetFlags(RequestFlags.AllowQuery);
    }
}
