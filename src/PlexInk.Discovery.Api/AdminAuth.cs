using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

internal sealed class AdminAuth(IOptionsMonitor<AuthenticationSchemeOptions> opts,ILoggerFactory logs,UrlEncoder encoder,IConfiguration cfg)
    :AuthenticationHandler<AuthenticationSchemeOptions>(opts,logs,encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var result=AuthenticateResult.NoResult();
        if(AuthenticationHeaderValue.TryParse(Request.Headers.Authorization,out var auth)&&auth.Scheme.Equals("Basic",StringComparison.OrdinalIgnoreCase)&&auth.Parameter!=null)
        {
            try
            {
                var expected=Encoding.UTF8.GetBytes((cfg["Admin:Username"]??"admin")+":"+cfg["Admin:Password"]);
                if(CryptographicOperations.FixedTimeEquals(SHA256.HashData(Convert.FromBase64String(auth.Parameter)),SHA256.HashData(expected)))
                {
                    var principal=new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name,"operator"),new Claim(ClaimTypes.Role,"Administrator")],Scheme.Name));
                    result=AuthenticateResult.Success(new AuthenticationTicket(principal,Scheme.Name));
                }
                else result=AuthenticateResult.Fail("Invalid credentials.");
            }catch(FormatException){result=AuthenticateResult.Fail("Invalid credentials.");}
        }
        return Task.FromResult(result);
    }
    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.Headers.WWWAuthenticate="Basic realm=\"PlexInk Discovery\", charset=\"UTF-8\"";
        return base.HandleChallengeAsync(properties);
    }
}
