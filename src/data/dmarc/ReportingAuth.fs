namespace DmarcReporting

open System
open System.IdentityModel.Tokens.Jwt
open System.Security.Claims
open System.Threading
open DmarcProcessor
open Microsoft.Azure.Functions.Worker.Http
open Microsoft.IdentityModel.Protocols
open Microsoft.IdentityModel.Protocols.OpenIdConnect
open Microsoft.IdentityModel.Tokens

module ReportingAuth =
    type private Settings =
        { TenantId: Guid
          Audience: string
          Scope: string
          UserRole: string
          ApplicationRole: string
          Configuration: ConfigurationManager<OpenIdConnectConfiguration> }

    let private settings =
        lazy
            let tenant = Domain.guidSetting "ReportingTenantId"
            let authority = $"https://login.microsoftonline.com/{tenant:D}/v2.0"
            { TenantId = tenant
              Audience = Domain.guidSetting "ReportingApiClientId" |> fun id -> id.ToString("D")
              Scope = Domain.required "ReportingReadScope"
              UserRole = Domain.required "ReportingUserRole"
              ApplicationRole = Domain.required "ReportingApplicationRole"
              Configuration = ConfigurationManager<OpenIdConnectConfiguration>(
                  $"{authority}/.well-known/openid-configuration", OpenIdConnectConfigurationRetriever()) }

    let private hasClaim (principal: ClaimsPrincipal) (name: string) value =
        principal.FindAll(name) |> Seq.exists (fun claim -> claim.Value = value)

    let challenge () =
        let tenant = Domain.guidSetting "ReportingTenantId"
        $"Bearer authorization_uri=\"https://login.microsoftonline.com/{tenant:D}/oauth2/authorize\""

    let authorize (request: Microsoft.Azure.Functions.Worker.Http.HttpRequestData) (cancellationToken: CancellationToken) =
        task {
            let mutable headers = Unchecked.defaultof<System.Collections.Generic.IEnumerable<string>>
            if not (request.Headers.TryGetValues("Authorization", &headers)) then
                return 401
            else
                let values = headers |> Seq.toArray
                if values.Length <> 1 || not (values.[0].StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) then
                    return 401
                else
                    let token = values.[0].Substring(7).Trim()
                    if String.IsNullOrEmpty(token) || token.Length > 16384 then
                        return 401
                    else
                        let config = settings.Value
                        let! discovery = config.Configuration.GetConfigurationAsync(cancellationToken)
                        let issuer = $"https://login.microsoftonline.com/{config.TenantId:D}/v2.0"
                        let validation =
                            TokenValidationParameters(
                                ValidateIssuer = true,
                                ValidIssuer = issuer,
                                ValidateAudience = true,
                                ValidAudience = config.Audience,
                                ValidateLifetime = true,
                                RequireExpirationTime = true,
                                RequireSignedTokens = true,
                                ValidateIssuerSigningKey = true,
                                IssuerSigningKeys = discovery.SigningKeys,
                                ValidAlgorithms = [| SecurityAlgorithms.RsaSha256 |])
                        let handler = JwtSecurityTokenHandler(MapInboundClaims = false)
                        try
                            let mutable validated = Unchecked.defaultof<SecurityToken>
                            let principal = handler.ValidateToken(token, validation, &validated)
                            if not (hasClaim principal "tid" (config.TenantId.ToString("D")))
                               || not (hasClaim principal "ver" "2.0") then
                                return 401
                            else
                                let scopes = principal.FindAll("scp") |> Seq.collect (fun claim -> claim.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                                let delegated =
                                    Seq.contains config.Scope scopes && hasClaim principal "roles" config.UserRole
                                let application =
                                    not (principal.HasClaim(fun claim -> claim.Type = "scp"))
                                    && hasClaim principal "idtyp" "app"
                                    && hasClaim principal "roles" config.ApplicationRole
                                return if delegated || application then 200 else 403
                        with
                        | :? SecurityTokenSignatureKeyNotFoundException ->
                            config.Configuration.RequestRefresh()
                            return 401
                        | :? SecurityTokenException
                        | :? ArgumentException -> return 401
        }
