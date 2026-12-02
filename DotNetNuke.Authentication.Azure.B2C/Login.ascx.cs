#region Copyright

// 
// Intelequia Software solutions - https://intelequia.com
// Copyright (c) 2019
// by Intelequia Software Solutions
// 
// Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated 
// documentation files (the "Software"), to deal in the Software without restriction, including without limitation 
// the rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and 
// to permit persons to whom the Software is furnished to do so, subject to the following conditions:
// 
// The above copyright notice and this permission notice shall be included in all copies or substantial portions 
// of the Software.
// 
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED 
// TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL 
// THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF 
// CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER 
// DEALINGS IN THE SOFTWARE.

#endregion

#region Usings

using System;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Web;
using DotNetNuke.Authentication.Azure.B2C.Components;
using DotNetNuke.Common;
using DotNetNuke.Common.Utilities;
using DotNetNuke.Entities.Portals;
using DotNetNuke.Services.Authentication;
using DotNetNuke.Services.Authentication.OAuth;
using DotNetNuke.Services.Exceptions;
using DotNetNuke.Services.Localization;
using DotNetNuke.UI.Skins.Controls;
using log4net;

#endregion

namespace DotNetNuke.Authentication.Azure.B2C
{
    public partial class Login : OAuthLoginBase
    {
        private ILog _logger = LogManager.GetLogger(typeof(Login));
        private AzureConfig config;

        protected override string AuthSystemApplicationName => AzureConfig.ServiceName;

        public override bool SupportsRegistration => true;

        protected override void AddCustomProperties(NameValueCollection properties)
        {
            ((AzureClient) OAuthClient).AddCustomProperties(properties);
        }

        protected override UserData GetCurrentUser()
        {
            return OAuthClient.GetCurrentUser<AzureUserData>();
        }

        protected override void OnInit(EventArgs e)
        {
            base.OnInit(e);

            loginButton.Click += loginButton_Click;
            registerButton.Click += loginButton_Click;

            OAuthClient = new AzureClient(PortalId, Mode);

            loginItem.Visible = (Mode == AuthMode.Login);
            registerItem.Visible = (Mode == AuthMode.Register);


            _logger.Debug($"Login.OnInit: Request URL = {Request.RawUrl}");

            config = new AzureConfig(AzureConfig.ServiceName, PortalId);
            var hasVerificationCode = ((AzureClient)OAuthClient).IsCurrentService() && OAuthClient.HaveVerificationCode();
            if ((config.AutoRedirect && Request["legacy"] != "1") 
                || hasVerificationCode 
                || (Request["error_description"]?.IndexOf("AADB2C90118") > -1)
                || (Request["error_description"]?.IndexOf("AADB2C90091") > -1))
                loginButton_Click(null, null);
        }

        private void loginButton_Click(object sender, EventArgs e)
        {
            _logger.Debug($"Login.loginButton_Click Start");
            var error = Request["error"];
            var errorDescription = Request["error_description"];
            // AADB2C90118: The user has forgotten their password ==> Login with forgot password policy
            if (!string.IsNullOrEmpty(error)
                && !string.IsNullOrEmpty(errorDescription)
                && errorDescription.IndexOf("AADB2C90118") == -1)
            {
                // AADB2C90091: The user has cancelled entering self-asserted information. 
                // User clicked on Cancel when resetting the password => Redirect to the login page
                if (errorDescription.IndexOf("AADB2C90091") > -1)
                {
                    _logger.Debug($"Login.loginButton_Click: AADB2C90091: The user has cancelled entering self-asserted information. User clicked on Cancel when resetting the password => Redirect to the login page");
                    Response.Redirect(Common.Utils.GetLoginUrl(PortalSettings.Current, Request), true);
                }
                else
                {
                    var errorTemplate = Localization.GetString("LoginError", LocalResourceFile);
                    _logger.Error(string.Format(errorTemplate, error, errorDescription));
                    if (string.IsNullOrEmpty(config.OnErrorUri))
                    {
                        var errorMessage = string.Format(errorTemplate, HttpUtility.HtmlEncode(error), HttpUtility.HtmlEncode(errorDescription));
                        UI.Skins.Skin.AddModuleMessage(this, errorMessage, ModuleMessage.ModuleMessageType.RedError);
                    }
                    else
                    {
                        Response.Redirect($"{config.OnErrorUri}?error={HttpUtility.UrlEncode(error)}&error_description={HttpUtility.UrlEncode(errorDescription)}");
                    }
                }
            }           
            else
            {
                if (errorDescription?.IndexOf("AADB2C90118") > -1)
                {
                    ((AzureClient)OAuthClient).Policy = AzureClient.PolicyEnum.PasswordResetPolicy;
                }
                _logger.Debug($"Login.loginButton_Click: Calling Authorize");
                AuthorisationResult result = OAuthClient.Authorize();
                _logger.Debug($"Login.loginButton_Click: result={result}");
                if (result == AuthorisationResult.Denied)
                {
                    _logger.Debug($"Login control - Authorization has been denied");
                    if (string.IsNullOrEmpty(config.OnErrorUri))
                    {
                        UI.Skins.Skin.AddModuleMessage(this, Localization.GetString("PrivateConfirmationMessage", Localization.SharedResourceFile), ModuleMessage.ModuleMessageType.YellowWarning);
                    }
                    else
                    {
                        var errorMessage = !string.IsNullOrEmpty(((AzureClient)OAuthClient).UnauthorizedReason) ? ((AzureClient)OAuthClient).UnauthorizedReason : Localization.GetString("PrivateConfirmationMessage", Localization.SharedResourceFile);
                        Response.Redirect($"{config.OnErrorUri}?error=Denied&error_description={HttpContext.Current.Server.UrlEncode(errorMessage)}");
                    }
                }
            }
            _logger.Debug($"Login.loginButton_Click End");
        }


    }
}