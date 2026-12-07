using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Sky.PlayerInfo.Service;

/// <summary>Answers 404 when a request needed the player's active profile and there is none (for example a player without SkyBlock data).</summary>
public class ProfileNotFoundFilter : IExceptionFilter
{
    public void OnException(ExceptionContext context)
    {
        if (context.Exception is not ProfileNotFoundException)
            return;
        context.Result = new NotFoundObjectResult(context.Exception.Message);
        context.ExceptionHandled = true;
    }
}
