using DotNetNuke.Authentication.Azure.B2C.Components.Models;
using DotNetNuke.Authentication.Azure.B2C.Data;
using DotNetNuke.Instrumentation;
using UserController = DotNetNuke.Entities.Users.UserController;
using UserInfo = DotNetNuke.Entities.Users.UserInfo;
using Microsoft.Graph;
using Microsoft.Identity.Client;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Configuration;
using System.IdentityModel.Tokens.Jwt;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using System.Web;
using System.Web.Caching;

namespace DotNetNuke.Authentication.Azure.B2C.Components.Graph
{
    public class GraphClient
    {
        private static string[] Scopes = new[] { "https://graph.microsoft.com/.default" };
        private const string UserMembersToRetrieve = "id,displayName,surname,givenName,mail,mailNickname,otherMails,signInNames,userIdentities,identities,issuer,userPrincipalName,country,city,userType,accountEnabled,telephoneNumber,additionalData";
        private static readonly ILog Logger = LoggerSource.Instance.GetLogger(typeof(GraphClient));
        private const string AzureB2CUserTokenCookieName = "AzureB2CUserToken";

        private readonly IConfidentialClientApplication _app;

        // Required for Advanced Queries
        private readonly QueryOption OdataCount = new QueryOption("$count", "true");
        // Required for Advanced Queries
        private readonly HeaderOption EventualConsistency = new HeaderOption("ConsistencyLevel", "eventual");

        public string CustomUserAttributes { get; set; }
        public string B2CApplicationId { get; set; }
        public UserMapping PortalIdUserMapping { get; set; }

        public GraphClient(string clientId, string clientSecret, string tenant, string customUserAttributes = "", string b2cApplicationId = "", UserMapping portalIdUserMapping = null)
        {
            CustomUserAttributes = customUserAttributes;
            B2CApplicationId = b2cApplicationId;
            PortalIdUserMapping = portalIdUserMapping;
            _app = ConfidentialClientApplicationBuilder
                    .Create(clientId)
                    .WithClientSecret(clientSecret)
                    .WithAuthority(new Uri("https://login.microsoftonline.com/" + tenant))
                    .Build();

        }

        // Gets a Graph client configured with
        // the specified scopes
        private GraphServiceClient GetGraphClient()
        {
            return GraphServiceClientFactory.GetAuthenticatedGraphClient(async () =>
            {
                var token = await GetTokenAsync(_app);
                return token;
            }
            );
        }

        private async Task<string> GetTokenAsync(IConfidentialClientApplication app)
        {
            string[] ResourceIds = Scopes;
            try
            {
                var result = app.AcquireTokenForClient(ResourceIds).ExecuteSync();
                await Task.CompletedTask;
                return result.AccessToken;
            }
            catch (MsalClientException ex)
            {
                Logger.Error(ex);
                throw;
            }
        }

        private void AddAdvancedOptions(IBaseRequest request)
        {
            request.QueryOptions.Add(OdataCount);
            request.Headers.Add(EventualConsistency);

            // Add extra options
            var options = new JsonSerializerOptions
            {
                ReadCommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
                WriteIndented = true
            };

            Serializer serializer = new Serializer(options);
            IResponseHandler responseHandler = new ResponseHandler(serializer); // Our Response Handler with custom Serializer
            ((BaseRequest) request).WithResponseHandler(responseHandler);
        }

        public string GetExtensionAttributeName(string customAttributeName)
        {
            return $"extension_{B2CApplicationId.Replace("-", "")}_{customAttributeName.Replace(" ", "")}";
        }

        private string GetCustomUserExtensions()
        {
            var c = CustomUserAttributes;
            if (string.IsNullOrEmpty(c))
            {
                c = ConfigurationManager.AppSettings["AzureADB2C.CustomUserExtensions"] ?? "";
            }
            if (PortalIdUserMapping != null 
                && !string.IsNullOrEmpty(PortalIdUserMapping?.GetB2cCustomClaimName())
                && !c.Split(',').Any(x => x.ToLowerInvariant() == PortalIdUserMapping?.GetB2cCustomClaimName()))
            {
                c = c + (string.IsNullOrEmpty(c) ? "" : ",") + PortalIdUserMapping?.GetB2cCustomClaimName();
            }
            return string.Join(",", c.Split(',').Select(x => GetExtensionAttributeName(x)));
        }

        public User GetUser(string objectId)
        {
            var graphClient = GetGraphClient();
            return graphClient.Users[objectId]
                .Request()
                .Select($"{UserMembersToRetrieve},{GetCustomUserExtensions()}")
                .GetSync();
        }

        /// <summary>
        /// Gets the current user from Microsoft Graph. It first reads the AzureB2CUserToken cookie
        /// from the current HTTP request and queries Graph using the "sub" claim (B2C object ID).
        /// The cookie only lives as long as the B2C token (60 minutes by default) while the DNN
        /// session can last much longer, so when the cookie is missing or the lookup fails, the
        /// user is resolved from the currently logged in DNN user instead (see <see cref="GetUserByDnnUser"/>).
        /// </summary>
        /// <returns>The Graph User for the currently authenticated user, or null if not found.</returns>
        public User GetCurrentUser()
        {
            var httpContext = HttpContext.Current;
            if (httpContext == null)
            {
                Logger.Warn("GetCurrentUser: No HTTP context available");
                return null;
            }

            var user = GetUserFromTokenCookie(httpContext);
            if (user != null)
            {
                return user;
            }

            var dnnUser = httpContext.Request.IsAuthenticated ? UserController.Instance.GetCurrentUserInfo() : null;
            if (dnnUser == null || dnnUser.UserID <= 0)
            {
                Logger.Warn("GetCurrentUser: The B2C token cookie is not available and there is no authenticated DNN user");
                return null;
            }

            user = GetUserByDnnUser(dnnUser);
            if (user == null)
            {
                Logger.Warn($"GetCurrentUser: Could not find the B2C user for DNN user {dnnUser.UserID}");
            }
            return user;
        }

        private User GetUserFromTokenCookie(HttpContext httpContext)
        {
            try
            {
                var cookie = httpContext.Request.Cookies[AzureB2CUserTokenCookieName];
                if (cookie == null || string.IsNullOrEmpty(cookie.Value))
                {
                    Logger.Debug("GetCurrentUser: AzureB2CUserToken cookie not found or empty");
                    return null;
                }

                NameValueCollection qparams = HttpUtility.ParseQueryString(cookie.Value);
                var oauthToken = qparams["oauth_token"];
                if (string.IsNullOrEmpty(oauthToken))
                {
                    Logger.Debug("GetCurrentUser: oauth_token not found in cookie");
                    return null;
                }

                var jwt = new JwtSecurityToken(oauthToken);

                // Try to get the user by the "sub" claim (B2C object ID) 
                var subClaim = jwt.Claims.FirstOrDefault(c => c.Type == "sub")?.Value;
                if (string.IsNullOrEmpty(subClaim))
                {
                    Logger.Debug("GetCurrentUser: No 'sub' claim found in token");
                    return null;
                }
                return GetUser(subClaim);
            }
            catch (Exception ex)
            {
                Logger.Warn($"GetCurrentUser: Could not retrieve the user from the B2C token cookie: {ex.Message}", ex);
                return null;
            }
        }

        /// <summary>
        /// Gets the B2C user linked to a DNN user created by this provider. The DNN username holds the
        /// value of the B2C claim mapped to the DNN "Id" property (the object ID by default), optionally
        /// prefixed with "AzureB2C-". Falls back to a lookup by email when the user can't be resolved that way.
        /// Unlike <see cref="GetCurrentUser"/>, this doesn't depend on the request cookies, so it can be used
        /// for any user (i.e. from order workflows, webhooks or scheduled tasks).
        /// </summary>
        /// <returns>The Graph User linked to the DNN user, or null if not found.</returns>
        public User GetUserByDnnUser(UserInfo userInfo)
        {
            if (userInfo == null)
            {
                throw new ArgumentNullException(nameof(userInfo));
            }

            var settings = new AzureConfig(AzureConfig.ServiceName, userInfo.PortalID);
            var userPrefix = $"{AzureConfig.ServiceName}-";
            var username = userInfo.Username ?? "";
            if (settings.UsernamePrefixEnabled)
            {
                username = username.StartsWith(userPrefix, StringComparison.OrdinalIgnoreCase)
                    ? username.Substring(userPrefix.Length)
                    : "";   // Not a B2C user, try by email below
            }

            User user = null;
            if (!string.IsNullOrEmpty(username))
            {
                try
                {
                    user = GetUserByIdClaimValue(settings, username);
                }
                catch (Exception ex)
                {
                    Logger.Warn($"GetUserByDnnUser: Could not retrieve the B2C user for DNN user {userInfo.UserID} by username: {ex.Message}", ex);
                }
            }

            if (user == null && !string.IsNullOrEmpty(userInfo.Email))
            {
                user = GetUserByEmail(userInfo.Email, GetIssuerTenantName(settings));
            }
            return user;
        }

        private User GetUserByIdClaimValue(AzureConfig settings, string value)
        {
            var idUserMapping = UserMappingsRepository.Instance.GetUserMapping("Id", settings.UseGlobalSettings ? -1 : settings.PortalID);
            var claimName = string.IsNullOrEmpty(idUserMapping?.B2cClaimName) ? "sub" : idUserMapping.B2cClaimName;
            switch (claimName.ToLowerInvariant())
            {
                case "sub":
                case "oid":
                    if (!Guid.TryParse(value, out _))
                    {
                        return null;
                    }
                    try
                    {
                        return GetUser(value);
                    }
                    catch (ServiceException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
                    {
                        return null;
                    }
                case "emails":
                case "email":
                case "mail":
                    return GetUserByEmail(value, GetIssuerTenantName(settings));
                default:
                    var attributeName = idUserMapping.GetB2cCustomAttributeName(settings.PortalID);
                    if (string.IsNullOrEmpty(attributeName))
                    {
                        return null;
                    }
                    var graphClient = GetGraphClient();
                    return graphClient.Users
                        .Request()
                        .Filter($"{attributeName} eq '{value.Replace("'", "''")}'")
                        .Select($"{UserMembersToRetrieve},{GetCustomUserExtensions()}")
                        .GetSync()?
                        .FirstOrDefault();
            }
        }

        private static string GetIssuerTenantName(AzureConfig settings)
        {
            var tenantName = ConfigurationManager.AppSettings["AzureADB2C.TenantName"];
            if (string.IsNullOrEmpty(tenantName))
            {
                tenantName = settings.TenantName;
            }
            if (!string.IsNullOrEmpty(tenantName) && !tenantName.Contains("."))
            {
                tenantName += ".onmicrosoft.com";
            }
            return tenantName;
        }

        public User GetUserByEmail(string email)
        {
            string tenantName = ConfigurationManager.AppSettings["AzureADB2C.TenantName"];
            return GetUserByEmail(email, tenantName);
        }

        public User GetUserByEmail(string email, string tenantName)
        {
            // Note that when filtering by email in the indentities collection, issuer and issuerAssignedId must be used together or will return an error indicating that complex queries are not supported.
            email = email.Replace("+", "%2B"); // Escape plus sign)
            var graphClient = GetGraphClient();
            IGraphServiceUsersCollectionPage result = graphClient.Users
                .Request()
                .Filter($"mail eq '{email}' or userPrincipalName eq '{email}' or otherMails/any(o:o eq '{email}')")
                .Select($"{UserMembersToRetrieve},{GetCustomUserExtensions()}")
                .GetSync();
            User user = result?.FirstOrDefault();
            if (user == null && !string.IsNullOrEmpty(tenantName))
            {
                result = graphClient.Users
                .Request()
                .Filter($"identities/any(c:c/issuer eq '{tenantName}' and c/issuerAssignedId eq '{email}')")
                .Select($"{UserMembersToRetrieve},{GetCustomUserExtensions()}")
                .GetSync();
                user = result?.FirstOrDefault();
            }
            return user;
        }

        public Group GetGroupByName(string groupName)
        {
            if (groupName.Contains("'"))
            {
                groupName = groupName.Replace("'", "''");
            }
            var graphClient = GetGraphClient();
            IGraphServiceGroupsCollectionPage result = graphClient.Groups
                .Request()
                .Filter($"displayName eq '{groupName}'")
                .GetSync();

            return result.FirstOrDefault();
        }

        public void DeleteMember(string groupId, string userId)
        {
            GraphServiceClient graphClient = GetGraphClient();
            graphClient.Groups[groupId].Members[userId].Reference
                .Request()
                .DeleteSync();
        }

        public IGraphServiceUsersCollectionPage GetAllUsers(string search = "", string skipToken = null)
        {
            var graphClient = GetGraphClient();
            var request = graphClient.Users.Request()
                .Select($"{UserMembersToRetrieve},{GetCustomUserExtensions()}")
                .Filter(search)
                .Top(100);
            
            if (!string.IsNullOrEmpty(skipToken))
            {
                request.QueryOptions.Add(new QueryOption("$skiptoken", skipToken));
            }
            
            if (string.IsNullOrEmpty(search))
            {
                request.OrderBy("displayName");
            }
                
            AddAdvancedOptions(request);

            return FixExtensionDataValues<IGraphServiceUsersCollectionPage>(request.GetSync());
        }

        // Workaround for "ValueKind" issue when deserializing from Microsoft Graph. Revisit this 
        private T FixExtensionDataValues<T>(dynamic obs)
        {
            foreach (var o in obs)
            {
                var data = o.AdditionalData;
                if (data != null)
                {
                    o.AdditionalData = new Dictionary<string, object>();
                    foreach (var d in data)
                    {
                        if (d.Key.StartsWith("extension_"))
                        {
                            o.AdditionalData.Add(d.Key, d.Value.ToString());
                        }
                    }
                }
            }
            return obs;
        }

        public void DeleteUser(string objectId)
        {
            var graphClient = GetGraphClient();
            graphClient.Users[objectId].Request().DeleteSync();
        }

        public User AddUser(User newUser)
        {
            if (newUser.AdditionalData == null)
            {
                newUser.AdditionalData = new Dictionary<string, object>();
            }

            var graphClient = GetGraphClient();
            return graphClient.Users.Request()
                .AddSync(newUser);
        }

        public User UpdateUser(User user)
        {
            var graphClient = GetGraphClient();
            return graphClient.Users[user.Id].Request()
                .UpdateSync(user);
        }

        public User UpdateUserPassword(User user)
        {
            // Downgrading the MS Graph Client from 4.x to 3.x, the user must be a new object instead of 
            // retrieving the current one
            var tmpGraphUser = GetUser(user.Id);
            //var tmpGraphUser = new User();
            tmpGraphUser.Id = user.Id;
            tmpGraphUser.PasswordProfile = new PasswordProfile()
            {
                ForceChangePasswordNextSignIn = user.PasswordProfile.ForceChangePasswordNextSignIn,
                Password = user.PasswordProfile.Password
            };

            // Note: if you get a "Insufficient privileges to complete the operation." error, ensure the service principal 
            // accessing graph has the "User administrator" or "Global Administrator" role.
            // See https://docs.microsoft.com/en-us/answers/questions/9024/error-while-updating-the-password-profile.html
            return UpdateUser(tmpGraphUser);
        }

        public IGraphServiceGroupsCollectionPage GetAllGroups(string search = "")
        {
            string filter = ConfigurationManager.AppSettings["AzureADB2C.GetAllGroups.Filter"];
            if (!string.IsNullOrEmpty(search))
            {
                if (!string.IsNullOrEmpty(filter))
                {
                    filter += " and ";
                }
                filter += $"startswith(displayName, '{search}')";
            }
            var graphClient = GetGraphClient();
            var request = graphClient.Groups.Request()
                .Filter(filter)
                .OrderBy("displayName");
            AddAdvancedOptions(request);
            return request.GetSync();
        }

        public List<Group> GetUserGroups(string userId)
        {
            var graphClient = GetGraphClient();
            var userGroups = graphClient
                .Users[userId]
                .MemberOf
                .Request()
                .GetSync();
            
            var allGroups = new List<Group>();
            
            // Iterate through all pages to get all groups
            while (userGroups != null && userGroups.Count > 0)
            {
                allGroups.AddRange(userGroups.OfType<Group>().ToList());
                userGroups = userGroups.NextPageRequest?.GetSync();
            }
            
            return allGroups;
        }

        public void UpdateGroupMembers(User user, List<Group> groups)
        {
            var graphClient = GetGraphClient();
            var userGroupsPage = graphClient.Users[user.Id].MemberOf.Request().GetSync();
            
            // Collect all user groups across all pages
            var usersGroups = new List<DirectoryObject>();
            while (userGroupsPage != null && userGroupsPage.Count > 0)
            {
                usersGroups.AddRange(userGroupsPage.ToList());
                userGroupsPage = userGroupsPage.NextPageRequest?.GetSync();
            }
            
            foreach (var group in usersGroups)
            {
                if (!groups.Any(g => g.Id == group.Id))
                {
                    // User is no longer a member of the group, remove it.
                    graphClient.Groups[group.Id].Members[user.Id].Reference.Request().DeleteSync();
                }
            }
            foreach (var group in groups)
            {
                if (!usersGroups.Any(g => g.Id == group.Id))
                {
                    // User is not a member of the group, add them.
                    graphClient.Groups[group.Id].Members.References.Request().AddSync(user);
                }
            }
        }

        public void AddGroupMember(string groupId, string userId)
        {
            var user = GetUser(userId);
            AddGroupMember(groupId, user);
        }
        public void AddGroupMember(string groupId, User user)
        {
            var graphClient = GetGraphClient();
            graphClient.Groups[groupId].Members.References.Request().AddSync(user);
        }

        public void RemoveGroupMember(string groupId, string userId)
        {
            var graphClient = GetGraphClient();
            graphClient.Groups[groupId].Members[userId].Reference.Request().DeleteSync();
        }

        public ProfilePhoto GetUserProfilePictureMetadata(string userId)
        {
            try
            {
                var graphClient = GetGraphClient();
                return graphClient.Users[userId].Photo.Request().GetSync();
            }
            catch (Exception ex)
            {
                if (Logger.IsDebugEnabled)
                {
                    Logger.Debug(ex.Message, ex);
                }
                // When the user doesn't have profile picture, the request throws a WebException
                return null;
            }
        }

        public byte[] GetUserProfilePicture(string userId)
        {
            try
            {
                var graphClient = GetGraphClient();
                var stream = graphClient.Users[userId].Photo.Content.Request().GetSync();
                using (var memoryStream = new MemoryStream())
                {
                    stream.CopyTo(memoryStream);
                    return memoryStream.ToArray();
                }
            }
            catch (WebException ex)
            {
                if (Logger.IsDebugEnabled)
                {
                    Logger.Debug(ex.Message, ex);
                }
                // When the user doesn't have profile picture or the API permission
                // User.Read.All for Type Application has not been consent
                return null;
            }
        }

        internal Microsoft.Graph.Application GetB2CExtensionApplication()
        {
            var graphClient = GetGraphClient();
            var apps = graphClient.Applications.Request().Filter("startswith(displayName, 'b2c-extensions-app')").GetSync();
            return apps?.FirstOrDefault();
        }
    }
}
