using Microsoft.AspNetCore.Http;

namespace Fixture;

public interface IEndpoint
{
    void Handle(HttpContext context);
}
