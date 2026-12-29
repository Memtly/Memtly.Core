using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Web;
using Memtly.Core.Attributes;
using Memtly.Core.BackgroundWorkers;
using Memtly.Core.Constants;
using Memtly.Core.Enums;
using Memtly.Core.Extensions;
using Memtly.Core.Helpers;
using Memtly.Core.Helpers.Database;
using Memtly.Core.Helpers.Notifications;
using Memtly.Core.Models;
using Memtly.Core.Models.Database;
using Memtly.Core.Resources.Templates.Email;
using Memtly.Core.Views.Account;
using Memtly.Core.Views.Account.Tabs;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Timeouts;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using TwoFactorAuthNet;

namespace Memtly.Core.Controllers
{
    [Authorize]
    public class AccountController : BaseController
    {
        private readonly ISettingsHelper _settings;
        private readonly IDatabaseHelper _database;
        private readonly IDeviceDetector _deviceDetector;
        private readonly IFileHelper _fileHelper;
        private readonly IImageHelper _imageHelper;
        private readonly IEncryptionHelper _encryption;
        private readonly INotificationHelper _notificationHelper;
        private readonly ISmtpClientWrapper _smtpClientWrapper;
        private readonly Helpers.IUrlHelper _url;
        private readonly IAuditHelper _audit;
        private readonly IIdentityHelper _identity;
        private readonly ILoggerFactory _loggerFactory;
        private readonly ILogger _logger;
        private readonly IStringLocalizer<Localization.Translations> _localizer;

        private readonly string RootDirectory;
        private readonly string AssetsDirectory;
        private readonly string TempDirectory;
        private readonly string UploadsDirectory;
        private readonly string ThumbnailsDirectory;
        private readonly string CustomResourcesDirectory;

        public AccountController(ISettingsHelper settings, IDatabaseHelper database, IDeviceDetector deviceDetector, IFileHelper fileHelper, IImageHelper imageHelper, IEncryptionHelper encryption, INotificationHelper notificationHelper, ISmtpClientWrapper smtpClientWrapper, Helpers.IUrlHelper url, IAuditHelper audit, IIdentityHelper identity, ILoggerFactory loggerFactory, IStringLocalizer<Localization.Translations> localizer)
            : base()
        {
            _settings = settings;
            _database = database;
            _deviceDetector = deviceDetector;
            _fileHelper = fileHelper;
            _imageHelper = imageHelper;
            _encryption = encryption;
            _notificationHelper = notificationHelper;
            _smtpClientWrapper = smtpClientWrapper;
            _url = url;
            _audit = audit;
            _identity = identity;
            _loggerFactory = loggerFactory;
            _logger = loggerFactory.CreateLogger<AccountController>();
            _localizer = localizer;

            RootDirectory = Path.GetDirectoryName(Assembly.GetEntryAssembly()!.Location)!;
            AssetsDirectory = Path.Combine(RootDirectory, Directories.Private.Assets);
            TempDirectory = Path.Combine(RootDirectory, Directories.Public.TempFiles);
            UploadsDirectory = Path.Combine(RootDirectory, Directories.Public.Uploads);
            ThumbnailsDirectory = Path.Combine(RootDirectory, Directories.Public.Thumbnails);
            CustomResourcesDirectory = Path.Combine(RootDirectory, Directories.Public.CustomResources);
        }

        [AllowAnonymous]
        [HttpGet]
        [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
        public IActionResult Login()
        {
            if (_identity.IsValid(User))
            {
                return RedirectToAction("Index", "Account");
            }

            return View();
        }

        [AllowAnonymous]
        [ValidateAntiForgeryToken]
        [HttpPost]
        public async Task<IActionResult> Login(LoginModel model)
        {
            try
            {
                model.Username = model.Username.Trim();

                var user = await _database.GetUserByUsername(model.Username);
                if (user != null)
                {
                    if (user.State == AccountState.PendingActivation)
                    {
                        return Json(new LoginResponse(true)
                        {
                            PendingActivation = true
                        });
                    }
                    else if (user.State == AccountState.Active && !user.IsLockedOut)
                    {
                        if (await _database.ValidateCredentials(user.Username, _encryption.Encrypt(model.Password, user.Username.ToLower())))
                        {
                            if (user.FailedLogins > 0)
                            {
                                await _database.ResetLockoutCount(user.Id);
                            }

                            var mfaSet = !string.IsNullOrEmpty(user.MultiFactorToken);
                            HttpContext.Session.SetString(SessionKey.MultiFactor.TokenSet, mfaSet.ToString().ToLower());

                            if (mfaSet)
                            {
                                return Json(new LoginResponse(true)
                                {
                                    MFAEnabled = true
                                });
                            }
                            else
                            {
                                await _audit.LogAction(user?.Id, _localizer["Audit_UserLoggedIn"].Value, AuditSeverity.Debug);

                                var name = $"{user!.Firstname} {user!.Lastname}".Trim();
                                if (string.IsNullOrWhiteSpace(name))
                                {
                                    name = user!.Username;
                                }

                                HttpContext.Session.SetString(SessionKey.Viewer.Identity, name);
                                HttpContext.Session.SetString(SessionKey.Viewer.EmailAddress, user?.Email ?? string.Empty);

                                return Json(new LoginResponse(await this.SetUserClaims(this.HttpContext, user)));
                            }
                        }
                        else
                        {
                            await this.FailedLoginDetected(model, user);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"{_localizer["Login_Failed"].Value} - {ex?.Message}");
            }

            return Json(new LoginResponse(false));
        }

        [AllowAnonymous]
        [HttpGet]
        [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
        public IActionResult Register()
        {
            if (_identity.IsValid(User))
            {
                return RedirectToAction("Index", "Account");
            }

            return View();
        }

        [AllowAnonymous]
        [ValidateAntiForgeryToken]
        [HttpPost]
        public async Task<IActionResult> Register(RegisterModel model)
        {
            if (await _settings.GetOrDefault(MemtlyConfiguration.Account.Registration.Enabled, true))
            {
                try
                {
                    if (string.IsNullOrWhiteSpace(model?.Username) || model.Username.Length < 5 || model.Username.Length > 20 || !Regex.IsMatch(model.Username, @"^[a-zA-Z0-9\-\s-_~]+$", RegexOptions.Compiled))
                    {
                        return Json(new { success = false, message = _localizer["Registration_Invalid_Username"].Value });
                    }
                    else if (string.IsNullOrWhiteSpace(model?.Firstname) || model.Firstname.Length < 1 || model.Firstname.Length > 50)
                    {
                        return Json(new { success = false, message = _localizer["Registration_Invalid_Firstname"].Value });
                    }
                    else if (string.IsNullOrWhiteSpace(model?.Lastname) || model.Lastname.Length < 1 || model.Lastname.Length > 50)
                    {
                        return Json(new { success = false, message = _localizer["Registration_Invalid_Lastname"].Value });
                    }
                    else if (string.IsNullOrWhiteSpace(model?.EmailAddress) || !EmailValidationHelper.IsValid(model.EmailAddress))
                    {
                        return Json(new { success = false, message = _localizer["Registration_Invalid_Email"].Value });
                    }
                    else if (string.IsNullOrWhiteSpace(model?.Password) || !PasswordHelper.IsValid(model.Password))
                    {
                        return Json(new { success = false, message = _localizer["Registration_Invalid_Password"].Value });
                    }
                    else if (PasswordHelper.IsWeak(model.Password))
                    {
                        return Json(new { success = false, message = _localizer["Registration_Weak_Password"].Value });
                    }
                    else if (string.IsNullOrWhiteSpace(model?.ConfirmPassword) || !model.ConfirmPassword.Equals(model.Password))
                    {
                        return Json(new { success = false, message = _localizer["Registration_Confirm_Password_Missmatch"].Value });
                    }
                    else if (await _database.GetUserByUsername(model.Username) != null)
                    {
                        return Json(new { success = false, message = _localizer["Registration_Username_Taken"].Value });
                    }
                    else if (await _database.GetUserByEmail(model.EmailAddress) != null)
                    {
                        return Json(new { success = false, message = _localizer["Registration_Email_Taken"].Value });
                    }
                    else
                    {
                        var requireEmailValidation = await _settings.GetOrDefault(MemtlyConfiguration.Notifications.Smtp.Enabled, false)
                            && await _settings.GetOrDefault(MemtlyConfiguration.Account.Registration.RequireEmailValidation, true);

                        var user = await _database.AddUser(new UserModel()
                        {
                            Username = model.Username.Trim().ToLower(),
                            Firstname = model.Firstname?.Trim(),
                            Lastname = model.Lastname?.Trim(),
                            Email = model.EmailAddress.Trim().ToLower(),
                            Password = _encryption.Encrypt(model.Password, model.Username.ToLower()),
                            State = requireEmailValidation ? AccountState.PendingActivation : AccountState.Active,
                            Level = UserLevel.Basic,
                            Tier = PaidTier.None
                        });

                        if (user?.Id != null && user.Id > 0 && !string.IsNullOrWhiteSpace(user.Email))
                        {
                            try
                            {
                                var emailHelper = new EmailHelper(_settings, _smtpClientWrapper, _loggerFactory.CreateLogger<EmailHelper>(), _localizer);
                                if (requireEmailValidation)
                                {
                                    await emailHelper.SendTo(user.Email, _localizer["Registration_Success_Title"].Value, new BasicEmail()
                                    {
                                        Title = _localizer["Registration_Success_Title"].Value,
                                        Message = _localizer["Registration_Success_Verification"].Value,
                                        Link = new BasicEmailLink()
                                        {
                                            Heading = _localizer["Verify"].Value,
                                            Value = _url.GenerateFullUrl(HttpContext?.Request, "/Account/VerifyEmail", new List<KeyValuePair<string, string>>
                                                {
                                                    new KeyValuePair<string, string>("data", EncodingHelper.Base64Encode(JsonSerializer.Serialize(new EmailVerificationModel()
                                                    {
                                                        Username = user.Username,
                                                        Validator = await _database.SetUserSecret(user.Id, PasswordHelper.GenerateSecretCode())
                                                    })))
                                                })
                                        }
                                    });
                                }
                                else
                                {
                                    await CreateDefaultUserGallery(user);

                                    await emailHelper.SendTo(model.EmailAddress, _localizer["Registration_Success_Title"].Value, new BasicEmail()
                                    {
                                        Title = _localizer["Registration_Success_Title"].Value,
                                        Message = _localizer["Registration_Success_Message"].Value,
                                        Link = new BasicEmailLink()
                                        {
                                            Heading = _localizer["Visit"].Value,
                                            Value = _url.GenerateBaseUrl(HttpContext?.Request, "/Account/Login")
                                        }
                                    });
                                }

                                await _audit.LogAction(user.Id, $"{_localizer["Audit_Account_Registered"].Value}", AuditSeverity.Debug);
                            }
                            catch (Exception ex)
                            {
                                _logger.LogError(ex, $"{_localizer["Registration_Email_Send_Failed"].Value} Email: '{model.EmailAddress}'");
                            }

                            return Json(new { success = true, validation = requireEmailValidation });
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, $"{_localizer["Registration_Failed"].Value} - {ex?.Message}");
                }
            }

            return Json(new { success = false });
        }

        [AllowAnonymous]
        [HttpGet]
        public async Task<IActionResult> VerifyEmail(string data)
        {
            if (!string.IsNullOrWhiteSpace(data) && await _settings.GetOrDefault(MemtlyConfiguration.Account.Registration.Enabled, true))
            {
                try
                {
                    var json = EncodingHelper.Base64Decode(HttpUtility.UrlDecode(data));
                    var model = JsonSerializer.Deserialize<EmailVerificationModel>(json);
                    if (!string.IsNullOrWhiteSpace(model?.Username) && !string.IsNullOrWhiteSpace(model?.Validator))
                    {
                        var user = await _database.GetUserByUsername(model.Username);
                        if (user != null)
                        { 
                            if (await _database.VerifyUserSecret(user.Id, model.Validator))
                            {
                                user.State = AccountState.Active;

                                await _database.SetUserSecret(user.Id, PasswordHelper.GenerateSecretCode());
                                await CreateDefaultUserGallery(user);

                                await _audit.LogAction(user.Id, $"{_localizer["Audit_Email_Verified"].Value}", AuditSeverity.Debug);

                                if ((await _database.EditUser(user))?.State == user.State && await this.SetUserClaims(this.HttpContext, user))
                                {
                                    return new RedirectToActionResult("Index", "Account", null, false);
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, $"{_localizer["Registration_Invalid_Verification_Link"].Value} - {ex?.Message}");
                }
            }

            return await ErrorResponse(ErrorCode.InvalidVerificationLink);
        }

        [AllowAnonymous]
        [HttpGet]
        [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
        public IActionResult ForgotPassword()
        {
            return View();
        }

        [AllowAnonymous]
        [ValidateAntiForgeryToken]
        [HttpPost]
        public async Task<IActionResult> ForgotPassword(string emailAddress)
        {
            if (!string.IsNullOrWhiteSpace(emailAddress))
            {
                try
                {
                    var user = await _database.GetUserByEmail(emailAddress);
                    if (user != null && !string.IsNullOrWhiteSpace(user?.Email))
                    {
                        await new EmailHelper(_settings, _smtpClientWrapper, _loggerFactory.CreateLogger<EmailHelper>(), _localizer)
                            .SendTo(user.Email, _localizer["Password_Reset_Requested_Title"].Value, new BasicEmail()
                            {
                                Title = _localizer["PasswordReset"].Value,
                                Message = _localizer["Password_Reset_Requested_Message"].Value,
                                Link = new BasicEmailLink()
                                {
                                    Heading = _localizer["Visit"].Value,
                                    Value = _url.GenerateFullUrl(HttpContext?.Request, "/Account/ResetPassword", new List<KeyValuePair<string, string>>
                                    {
                                        new KeyValuePair<string, string>("data", EncodingHelper.Base64Encode(JsonSerializer.Serialize(new EmailVerificationModel()
                                        {
                                            Username = user.Username,
                                            Validator = await _database.SetUserSecret(user.Id, PasswordHelper.GenerateSecretCode())
                                        })))
                                    })
                                }
                            });

                        await _audit.LogAction(user.Id, $"{_localizer["Audit_Forgot_Password"].Value}", AuditSeverity.Verbose);

                        return Json(new { success = true });
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, $"{_localizer["ForgotPassword_Failed"].Value}. EmailAddress: '{emailAddress}' - {ex?.Message}");
                }
            }

            return Json(new { success = false });
        }

        [AllowAnonymous]
        [HttpGet]
        public async Task<IActionResult> ResetPassword(string data)
        {
            if (!string.IsNullOrWhiteSpace(data) && await _settings.GetOrDefault(MemtlyConfiguration.Account.Registration.Enabled, true))
            {
                try
                {
                    var json = EncodingHelper.Base64Decode(HttpUtility.UrlDecode(data));
                    var model = JsonSerializer.Deserialize<EmailVerificationModel>(json);
                    if (!string.IsNullOrWhiteSpace(model?.Username) && !string.IsNullOrWhiteSpace(model?.Validator))
                    {
                        var user = await _database.GetUserByUsername(model.Username);
                        if (user != null && !string.IsNullOrWhiteSpace(user.Email))
                        {
                            if (await _database.VerifyUserSecret(user.Id, model.Validator))
                            {
                                return View(new ResetPasswordViewModel()
                                {
                                    Data = data
                                });
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, $"{_localizer["ResetPassword_Invalid_Reset_Link"].Value} - {ex?.Message}");
                }
            }

            return await ErrorResponse(ErrorCode.InvalidPasswordResetLink);
        }

        [AllowAnonymous]
        [ValidateAntiForgeryToken]
        [HttpPost]
        public async Task<IActionResult> ResetPassword(ResetPasswordModel model)
        {
            if (await _settings.GetOrDefault(MemtlyConfiguration.Account.Registration.Enabled, true) && !string.IsNullOrWhiteSpace(model?.Data))
            {
                try
                {
                    if (string.IsNullOrWhiteSpace(model?.Password) || !PasswordHelper.IsValid(model.Password))
                    {
                        return Json(new { success = false, message = _localizer["Registration_Invalid_Password"].Value });
                    }
                    else if (PasswordHelper.IsWeak(model.Password))
                    {
                        return Json(new { success = false, message = _localizer["Registration_Weak_Password"].Value });
                    }
                    else if (string.IsNullOrWhiteSpace(model?.ConfirmPassword) || !model.ConfirmPassword.Equals(model.Password))
                    {
                        return Json(new { success = false, message = _localizer["Registration_Confirm_Password_Missmatch"].Value });
                    }
                    else
                    {
                        var json = EncodingHelper.Base64Decode(HttpUtility.UrlDecode(model.Data));
                        var data = JsonSerializer.Deserialize<EmailVerificationModel>(json);
                        if (!string.IsNullOrWhiteSpace(data?.Username) && !string.IsNullOrWhiteSpace(data?.Validator))
                        {
                            var user = await _database.GetUserByUsername(data.Username);
                            if (user != null && !string.IsNullOrWhiteSpace(user.Email))
                            {
                                if (await _database.VerifyUserSecret(user.Id, data.Validator))
                                {
                                    user.Password = _encryption.Encrypt(model.Password, user.Username.ToLower());

                                    if (await _database.ChangePassword(user))
                                    {
                                        await _database.SetUserSecret(user.Id, PasswordHelper.GenerateSecretCode());

                                        await new EmailHelper(_settings, _smtpClientWrapper, _loggerFactory.CreateLogger<EmailHelper>(), _localizer)
                                            .SendTo(user.Email, _localizer["Password_Reset_Changed_Title"].Value, new BasicEmail() 
                                            {
                                                Title = _localizer["PasswordReset"].Value,
                                                Message = _localizer["Password_Reset_Changed_Message"].Value,
                                                Link = new BasicEmailLink()
                                                {
                                                    Heading = _localizer["Visit"].Value,
                                                    Value = _url.GenerateBaseUrl(HttpContext?.Request, "/Account/Login")
                                                }
                                            });

                                        await _audit.LogAction(user.Id, $"{_localizer["Audit_Password_Reset"].Value}", AuditSeverity.Debug);

                                        return Json(new { success = true, username = user.Username, mfa = !string.IsNullOrWhiteSpace(user.MultiFactorToken) });
                                    }
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, $"{_localizer["PasswordReset_Failed"].Value} - {ex?.Message}");
                }
            }

            return Json(new { success = false });
        }

        [AllowAnonymous]
        [ValidateAntiForgeryToken]
        [HttpPost]
        public async Task<IActionResult> ValidateMultifactorAuth(LoginModel model)
        {
            if (!string.IsNullOrWhiteSpace(model?.Code))
            { 
                try
                {
                    model.Username = model.Username.Trim();

                    var user = await _database.GetUserByUsername(model.Username);
                    if (user != null && user.State == AccountState.Active && !user.IsLockedOut)
                    {
                        if (await _database.ValidateCredentials(user.Username, _encryption.Encrypt(model.Password, user.Username.ToLower())))
                        {
                            if (user.FailedLogins > 0)
                            {
                                await _audit.LogAction(user?.Id, _localizer["Audit_FailedLoginAttemptReset"].Value, AuditSeverity.Warning);
                                await _database.ResetLockoutCount(user.Id);
                            }

                            var mfaSet = !string.IsNullOrWhiteSpace(user.MultiFactorToken);
                            HttpContext.Session.SetString(SessionKey.MultiFactor.TokenSet, (!string.IsNullOrEmpty(user.MultiFactorToken)).ToString().ToLower());

                            if (mfaSet)
                            {
                                var tfa = new TwoFactorAuth(await _settings.GetOrDefault(MemtlyConfiguration.Basic.Title, "Memtly"));
                                if (tfa.VerifyCode(user.MultiFactorToken, model.Code))
                                {
                                    await _audit.LogAction(user?.Id, _localizer["Audit_MultiFactorPassed"].Value, AuditSeverity.Debug);
                                    return Json(new { success = await this.SetUserClaims(this.HttpContext, user) });
                                }
                            }
                            else
                            {
                                await _audit.LogAction(user?.Id, _localizer["Audit_UserLoggedIn"].Value, AuditSeverity.Debug);

                                var name = $"{user!.Firstname} {user!.Lastname}".Trim();
                                if (string.IsNullOrWhiteSpace(name))
                                {
                                    name = user!.Username;
                                }

                                HttpContext.Session.SetString(SessionKey.Viewer.Identity, name);
                                HttpContext.Session.SetString(SessionKey.Viewer.EmailAddress, user?.Email ?? string.Empty);

                                return Json(new { success = await this.SetUserClaims(this.HttpContext, user) });
                            }
                        }
                        else
                        {
                            await this.FailedLoginDetected(model, user);
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, $"{_localizer["Login_Failed"].Value} - {ex?.Message}");
                }
            }

            return Json(new { success = false });
        }

        [Authorize]
        [HttpGet]
        [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
        public async Task<IActionResult> Logout()
        {
            await _audit.LogAction(_identity.GetUserId(User), _localizer["Audit_LoggedOut"].Value, AuditSeverity.Verbose);
            this.HttpContext.Session.Clear();
            await this.HttpContext.SignOutAsync();
            return RedirectToAction("Index", "Account");
        }

        [HttpGet]
        public async Task<IActionResult> Index(AccountTabs? tab = null, string term = "", int page = 1, int limit = 50)
        {
            if (!_identity.IsValid(User))
            { 
                return Redirect("/");
            }

            var model = new IndexModel()
            {
                ActiveTab = tab ?? _identity.GetDefaultTab(User)
            };

            var deviceType = HttpContext.Session.GetString(SessionKey.Device.Type);
            if (string.IsNullOrWhiteSpace(deviceType))
            {
                deviceType = (await _deviceDetector.ParseDeviceType(Request.Headers["User-Agent"].ToString())).ToString();
                HttpContext.Session.SetString(SessionKey.Device.Type, deviceType ?? "Desktop");
            }

            try
            {
                var user = await _database.GetUser(_identity.GetUserId(User));
                if (user != null)
                {
                    model.Account = user;

                    if (_identity.IsPrivilegedUser(User))
                    {
                        if (model.ActiveTab == AccountTabs.Reviews)
                        {
                            model.PendingRequests = await GetPendingReviews(null, page, limit);
                            model.TotalItems = (await _database.GetGalleryItemCount(new GalleryItemSearch()
                            {
                                ItemState = new GalleryItemStateFilter()
                                {
                                    Pending = ItemOwner.All,
                                    Approved = ItemOwner.None
                                }
                            })
                            )[GalleryItemState.Pending.ToString()];
                        }
                        else if (model.ActiveTab == AccountTabs.Galleries)
                        {
                            model.Galleries = (await _database.GetGalleries(null, term, page, limit))?.Where(x => !x.Identifier.Equals(SystemGalleries.AllGallery, StringComparison.OrdinalIgnoreCase))?.ToList();
                            model.SharedGalleries = (await _database.GetGalleryShares(user.Id))?.ToList();
                            model.RecentGalleries = (await _database.GetGalleryHistory(user.Id))?.ToList();
                            if (model.Galleries != null)
                            {
                                var all = await _database.GetAllGallery();
                                if (all != null)
                                {
                                    model.Galleries.Add(all);
                                }
                            }
                            model.TotalItems = await _database.GetGalleryCount(null);
                        }
                        else if (model.ActiveTab == AccountTabs.Users)
                        {
                            model.Users = await _database.GetUsers(term, page, limit);
                            model.TotalItems = await _database.GetUserCount();
                        }
                        else if (model.ActiveTab == AccountTabs.Resources)
                        {
                            model.CustomResources = await _database.GetCustomResources(null, term, page, limit);
                            model.TotalItems = await _database.GetCustomResourceCount(null);
                        }
                        else if (model.ActiveTab == AccountTabs.Settings)
                        {
                            model.Settings = (await _database.GetAllSettings())?.ToDictionary(x => x.Id.ToUpper(), x => x.Value ?? string.Empty);
                            model.CustomResources = await _database.GetCustomResources();
                        }
                        else if (model.ActiveTab == AccountTabs.Audit)
                        {
                            model.AuditLogs = await _database.GetAuditLogs(null, string.Empty, AuditSeverity.Information, 10);
                        }
                    }
                    else
                    {
                        if (model.ActiveTab == AccountTabs.Reviews)
                        {
                            model.PendingRequests = await GetPendingReviews(user.Id, page, limit);
                            model.TotalItems = (await _database.GetGalleryItemCount(new GalleryItemSearch()
                            {
                                UserId = user.Id,
                                ItemState = new GalleryItemStateFilter()
                                {
                                    Pending = ItemOwner.UserOnly,
                                    Approved = ItemOwner.None
                                }
                            }))[$"User{GalleryItemState.Pending.ToString()}"];
                        }
                        else if (model.ActiveTab == AccountTabs.Galleries)
                        {
                            model.Galleries = await _database.GetGalleries(user.Id, term, page, limit);
                            model.SharedGalleries = (await _database.GetGalleryShares(user.Id))?.ToList(); 
                            model.RecentGalleries = (await _database.GetGalleryHistory(user.Id))?.ToList();
                            model.TotalItems = await _database.GetGalleryCount(user.Id);
                        }
                        else if (model.ActiveTab == AccountTabs.Users)
                        {
                            model.Users = new List<UserModel>() { user };
                            model.TotalItems = 1;
                        }
                        else if (model.ActiveTab == AccountTabs.Resources)
                        {
                            model.CustomResources = await _database.GetCustomResources(user.Id, term, page, limit);
                            model.TotalItems = await _database.GetCustomResourceCount(user.Id);
                        }
                        else if (model.ActiveTab == AccountTabs.Settings)
                        {
                            // Basic users do not have access to global site settings
                        }
                        else if (model.ActiveTab == AccountTabs.Audit)
                        {
                            model.AuditLogs = await _database.GetAuditLogs(user.Id);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"{_localizer["Pending_Uploads_Failed"].Value} - {ex?.Message}");
            }

            return View(model);
        }

        [HttpGet]
        [RequiresRole(GalleryPermission = GalleryPermissions.View)]
        public async Task<IActionResult> GalleriesList(GalleryType type = GalleryType.All, string term = "", int page = 1, int limit = 50)
        {
            if (!_identity.IsValid(User))
            {
                return Redirect("/");
            }

            var result = new GalleriesModel();

            try
            {
                var user = await _database.GetUser(_identity.GetUserId(User));
                if (user != null)
                {
                    if (_identity.IsPrivilegedUser(User))
                    {
                        result.Galleries = (await _database.GetGalleries(null, term, page, limit, type))?.Where(x => !x.Identifier.Equals(SystemGalleries.AllGallery, StringComparison.OrdinalIgnoreCase))?.ToList() ?? new List<GalleryModel>();
                        if (result.Galleries != null && (type == GalleryType.All || type == GalleryType.Collection) && (string.IsNullOrEmpty(term) || SystemGalleries.AllGallery.Contains(term, StringComparison.OrdinalIgnoreCase)))
                        {
                            var all = await _database.GetAllGallery();
                            if (all != null)
                            {
                                result.Galleries.Add(all);
                            }
                        }
                        result.TotalItems = await _database.GetGalleryCount(null, type);
                    }
                    else
                    {
                        result.Galleries = await _database.GetGalleries(user.Id, term, page, limit, type);
                        result.TotalItems = await _database.GetGalleryCount(user.Id, type);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"{_localizer["Gallery_List_Failed"].Value} - {ex?.Message}");
            }

            return PartialView("~/Views/Account/Partials/GalleriesList.cshtml", result);
        }

        [HttpGet]
        [RequiresRole(GalleryPermission = GalleryPermissions.View)]
        public async Task<IActionResult> SharedGalleriesList(GalleryType type = GalleryType.All, string term = "", int page = 1, int limit = 50)
        {
            if (!_identity.IsValid(User))
            {
                return Redirect("/");
            }

            var result = new GalleriesModel();

            try
            {
                var user = await _database.GetUser(_identity.GetUserId(User));
                if (user != null)
                {
                    result.SharedGalleries = (await _database.GetGalleryShares(user.Id, term, page, limit, type))?.Where(x => !x.GalleryIdentifier.Equals(SystemGalleries.AllGallery, StringComparison.OrdinalIgnoreCase))?.ToList() ?? new List<GalleryShareModel>();
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"{_localizer["Gallery_List_Failed"].Value} - {ex?.Message}");
            }

            return PartialView("~/Views/Account/Partials/SharedGalleriesList.cshtml", result);
        }

        [HttpGet]
        [RequiresRole(GalleryPermission = GalleryPermissions.View)]
        public async Task<IActionResult> RecentGalleriesList(GalleryType type = GalleryType.All, string term = "", int page = 1, int limit = 50)
        {
            if (!_identity.IsValid(User))
            {
                return Redirect("/");
            }

            var result = new GalleriesModel();

            try
            {
                var user = await _database.GetUser(_identity.GetUserId(User));
                if (user != null)
                {
                    result.RecentGalleries = (await _database.GetGalleryHistory(user.Id, term, page, limit, type))?.Where(x => !x.GalleryIdentifier.Equals(SystemGalleries.AllGallery, StringComparison.OrdinalIgnoreCase))?.ToList() ?? new List<GalleryHistoryModel>();
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"{_localizer["Gallery_List_Failed"].Value} - {ex?.Message}");
            }

            return PartialView("~/Views/Account/Partials/RecentGalleriesList.cshtml", result);
        }

        [HttpGet]
        [RequiresRole(ReviewPermission = ReviewPermissions.View)]
        public async Task<IActionResult> PendingReviews(int page = 1, int limit = 50)
        {
            if (!_identity.IsValid(User))
            {
                return Redirect("/");
            }

            var result = new ReviewsModel();

            try
            {
                var user = await _database.GetUser(_identity.GetUserId(User));
                if (user != null)
                {
                    if (_identity.IsPrivilegedUser(User))
                    {
                        result.PendingRequests = await GetPendingReviews(null, page, limit);
                        result.TotalItems = (await _database.GetGalleryItemCount(new GalleryItemSearch()
                        {
                            ItemState = new GalleryItemStateFilter()
                            {
                                Pending = ItemOwner.All,
                                Approved = ItemOwner.None
                            }
                        }))[GalleryItemState.Pending.ToString()];
                    }
                    else
                    {
                        result.PendingRequests = await GetPendingReviews(user.Id, page, limit);
                        result.TotalItems = (await _database.GetGalleryItemCount(new GalleryItemSearch()
                        {
                            UserId = user.Id,
                            ItemState = new GalleryItemStateFilter()
                            {
                                Pending = ItemOwner.UserOnly,
                                Approved = ItemOwner.None
                            }
                        }))[GalleryItemState.Pending.ToString()];
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"{_localizer["Pending_Uploads_Failed"].Value} - {ex?.Message}");
            }

            return PartialView("~/Views/Account/Partials/PendingReviews.cshtml", result);
        }

        [HttpGet]
        [RequiresRole(UserPermission = UserPermissions.View)]
        public async Task<IActionResult> UsersList(string term = "", int page = 1, int limit = 50, UserLevel level = UserLevel.All)
        {
            if (!_identity.IsValid(User))
            {
                return Redirect("/");
            }

            var result = new UsersModel();

            try
            {
                var user = await _database.GetUser(_identity.GetUserId(User));
                if (user != null)
                {
                    if (_identity.IsPrivilegedUser(User))
                    {
                        result.Users = await _database.GetUsers(term, page, limit, level);
                        result.TotalItems = await _database.GetUserCount(level);
                    }
                    else 
                    {
                        result.Users = new List<UserModel>() { user };
                        result.TotalItems = 1;
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"{_localizer["Users_List_Failed"].Value} - {ex?.Message}");
            }

            return PartialView("~/Views/Account/Partials/UsersList.cshtml", result);
        }

        [HttpGet]
        [RequiresRole(CustomResourcePermission = CustomResourcePermissions.View)]
        public async Task<IActionResult> CustomResources(string term = "", int page = 1, int limit = 50)
        {
            if (!_identity.IsValid(User))
            {
                return Redirect("/");
            }

            var result = new ResourcesModel();

            try
            {
                var user = await _database.GetUser(_identity.GetUserId(User));
                if (user != null)
                {
                    if (_identity.IsPrivilegedUser(User))
                    {
                        result.CustomResources = await _database.GetCustomResources(null, term, page, limit);
                        result.TotalItems = await _database.GetCustomResourceCount(null);
                    }
                    else
                    { 
                        result.CustomResources = await _database.GetCustomResources(user.Id, term, page, limit);
                        result.TotalItems = await _database.GetCustomResourceCount(user.Id);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"{_localizer["Custom_Resources_Failed"].Value} - {ex?.Message}");
            }

            return PartialView("~/Views/Account/Partials/CustomResources.cshtml", result);
        }

        [HttpGet]
        [RequiresRole(SettingsPermission = SettingsPermissions.View)]
        public async Task<IActionResult> SettingsPartial()
        {
            if (!_identity.IsValid(User))
            {
                return Redirect("/");
            }

            var model = new Views.Account.Partials.SettingsListModel();

            try
            {
                var user = await _database.GetUser(_identity.GetUserId(User));
                if (user != null)
                {
                    if (_identity.IsPrivilegedUser(User))
                    {
                        model.Settings = (await _database.GetAllSettings())?.ToDictionary(x => x.Id.ToUpper(), x => x.Value ?? string.Empty);
                        model.CustomResources = await _database.GetCustomResources();
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"{_localizer["Settings_Failed"].Value} - {ex?.Message}");
            }

            return PartialView("~/Views/Account/Partials/SettingsList.cshtml", model);
        }

        [HttpPost]
        [RequiresRole(SettingsPermission = SettingsPermissions.Gallery_Update)]
        [Route("Account/Settings")]
        public async Task<IActionResult> GallerySettingsPartial(int galleryId, GalleryType type = GalleryType.Basic)
        {
            if (!_identity.IsValid(User))
            {
                return Redirect("/");
            }

            var model = new Views.Account.Settings.Gallery.GalleryOverridesModel()
            {
                Type = type
            };

            try
            {
                var gallery = await _database.GetGallery(galleryId);
                if (!string.IsNullOrWhiteSpace(gallery?.Name))
                {
                    model.Settings = (await _database.GetAllSettings(gallery.Id))?.Where(x => x.Id.StartsWith(MemtlyConfiguration.Gallery.BaseKey, StringComparison.OrdinalIgnoreCase))?.ToDictionary(x => x.Id.ToUpper(), x => x.Value ?? string.Empty);
                    model.CustomResources = _identity.IsPrivilegedUser(User) ? await _database.GetCustomResources() : await _database.GetCustomResources(_identity.GetUserId(User));
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"{_localizer["Settings_Failed"].Value} - {ex?.Message}");
            }

            return PartialView("~/Views/Account/Settings/Gallery/GalleryOverrides.cshtml", model);
        }

        [HttpPost]
        [RequiresRole(ReviewPermission = ReviewPermissions.View)]
        public async Task<IActionResult> ReviewPhoto(int id, ReviewAction action)
        {
            if (_identity.IsValid(User))
            {
                try
                {
                    var review = await _database.GetGalleryItem(id);
                    if (review != null)
                    {
                        var gallery = await _database.GetGallery(review.GalleryId);
                        if (gallery != null && _identity.CanEdit(User, ReviewPermissions.View, gallery.Owner))
                        { 
                            var galleryDir = Path.Combine(UploadsDirectory, gallery.Identifier);
                            var reviewFile = Path.Combine(galleryDir, "Pending", review.Title);
                            if (action == ReviewAction.Approved)
                            {
                                _fileHelper.MoveFileIfExists(reviewFile, Path.Combine(galleryDir, review.Title));

                                review.State = GalleryItemState.Approved;
                                await _database.EditGalleryItem(review);

                                await _audit.LogAction(_identity.GetUserId(User), $"'{review.Title}' {_localizer["Audit_ItemApprovedInGallery"].Value} '{gallery.Identifier}'", AuditSeverity.Verbose);
                            }
                            else if (action == ReviewAction.Rejected)
                            {
                                var galleryOwner = await _database.GetUser(gallery.Owner);
                                var retain = galleryOwner!.CanUseFeature(FeaturePermissions.RetainRejectedItems) && await _settings.GetOrDefault(MemtlyConfiguration.Gallery.RetainRejectedItems, false, gallery.Id);
                                if (retain)
                                {
                                    var rejectedDir = Path.Combine(galleryDir, "Rejected");
                                    _fileHelper.CreateDirectoryIfNotExists(rejectedDir);
                                    _fileHelper.MoveFileIfExists(reviewFile, Path.Combine(rejectedDir, review.Title));
                                }
                                else
                                {
                                    _fileHelper.DeleteFileIfExists(reviewFile);

                                    var thumbnailDir = Path.Combine(ThumbnailsDirectory, gallery.Identifier);
                                    var thumbnailFile = Path.Combine(thumbnailDir, $"{Path.GetFileNameWithoutExtension(reviewFile)}.webp");
                                    _fileHelper.DeleteFileIfExists(thumbnailFile);
                                }

                                await _database.DeleteGalleryItem(review);

                                await _audit.LogAction(_identity.GetUserId(User), $"'{review.Title}' {_localizer["Audit_ItemRejectedInGallery"].Value} '{gallery.Identifier}'", AuditSeverity.Verbose);
                            }
                            else if (action == ReviewAction.Unknown)
                            {
                                throw new Exception(_localizer["Unknown_Review_Action"].Value);
                            }

                            return Json(new { success = true, action });
                        }
                    }
                    else
                    {
                        return Json(new { success = false, message = _localizer["Failed_Finding_File"].Value });
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, $"{_localizer["Failed_Reviewing_Media"].Value} - {ex?.Message}");
                }
            }

            return Json(new { success = false });
        }

        [HttpPost]
        [RequiresRole(ReviewPermission = ReviewPermissions.View)]
        public async Task<IActionResult> BulkReview(ReviewAction action, int[] ids)
        {
            if (_identity.IsValid(User))
            {
                try
                {
                    var userId = _identity.GetUserId(User);
                    var isBasicUser = _identity.IsBasicUser(User);

                    var items = (await _database.GetGalleryItems(new GalleryItemSearch()
                    {
                        UserId = userId,
                        ItemState = new GalleryItemStateFilter()
                        {
                            Pending = isBasicUser ? ItemOwner.UserOnly : ItemOwner.All,
                            Approved = ItemOwner.None
                        }
                    }))?.Where(x => ids == null || ids.Length == 0 || ids.Contains(x.Id));

                    if (items != null && items.Any())
                    {
                        foreach (var galleryGroup in items.GroupBy(x => x.GalleryId))
                        {
                            var gallery = await _database.GetGallery(galleryGroup.Key);
                            if (gallery != null && _identity.CanEdit(User, ReviewPermissions.View, gallery.Owner))
                            {
                                foreach (var review in galleryGroup)
                                {
                                    var galleryDir = Path.Combine(UploadsDirectory, gallery.Identifier);
                                    var reviewFile = Path.Combine(galleryDir, "Pending", review.Title);
                                    if (action == ReviewAction.Approved)
                                    {
                                        _fileHelper.MoveFileIfExists(reviewFile, Path.Combine(galleryDir, review.Title));

                                        review.State = GalleryItemState.Approved;
                                        await _database.EditGalleryItem(review);

                                        await _audit.LogAction(_identity.GetUserId(User), _localizer["Audit_BulkApproveReviews"].Value, AuditSeverity.Verbose);
                                    }
                                    else if (action == ReviewAction.Rejected)
                                    {
                                        var galleryOwner = await _database.GetUser(gallery.Owner);
                                        var retain = galleryOwner!.CanUseFeature(FeaturePermissions.RetainRejectedItems) && await _settings.GetOrDefault(MemtlyConfiguration.Gallery.RetainRejectedItems, false, gallery.Id);
                                        if (retain)
                                        {
                                            var rejectedDir = Path.Combine(galleryDir, "Rejected");
                                            _fileHelper.CreateDirectoryIfNotExists(rejectedDir);
                                            _fileHelper.MoveFileIfExists(reviewFile, Path.Combine(rejectedDir, review.Title));
                                        }
                                        else
                                        {
                                            _fileHelper.DeleteFileIfExists(reviewFile);

                                            var thumbnailDir = Path.Combine(ThumbnailsDirectory, gallery.Identifier);
                                            var thumbnailFile = Path.Combine(thumbnailDir, $"{Path.GetFileNameWithoutExtension(reviewFile)}.webp");
                                            _fileHelper.DeleteFileIfExists(thumbnailFile);
                                        }

                                        await _database.DeleteGalleryItem(review);

                                        await _audit.LogAction(_identity.GetUserId(User), _localizer["Audit_BulkRejectReviews"].Value, AuditSeverity.Verbose);
                                    }
                                    else if (action == ReviewAction.Unknown)
                                    {
                                        throw new Exception(_localizer["Unknown_Review_Action"].Value);
                                    }
                                }
                            }
                        }
                    }
                     
                    return Json(new { success = true, action });
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, $"{_localizer["Failed_Reviewing_Media"].Value} - {ex?.Message}");
                }
            }

            return Json(new { success = false });
        }

        [HttpPost]
        [RequiresRole(GalleryPermission = GalleryPermissions.Create)]
        public async Task<IActionResult> AddGallery(GalleryModel model)
        {
            if (_identity.IsValid(User))
            {
                if (!string.IsNullOrWhiteSpace(model?.Name))
                {
                    try
                    {
                        if (ProtectedValues.IsProtectedGalleryName(model.Name))
                        {
                            return Json(new { success = false, message = _localizer["Protected_Name"].Value });
                        }

                        var userId = _identity.GetUserId(User);
                        var userGalleries = await _database.GetGalleries(userId);

                        var alreadyExists = userGalleries.Any(x => x.Name.Equals(model.Name, StringComparison.OrdinalIgnoreCase)) || ((await _database.GetGalleryId(model.Identifier)) != null);
                        if (!alreadyExists)
                        {
                            if (userGalleries.Count() < _identity.GetGalleryLimit(User) && await _database.GetGalleryCount() < await _settings.GetOrDefault(MemtlyConfiguration.Basic.MaxGalleryCount, 1000000))
                            {
                                model.Identifier = GalleryHelper.IsValidGalleryIdentifier(model.Identifier) ? model.Identifier : GalleryHelper.GenerateGalleryIdentifier();
                                model.Owner = userId;

                                if (model.Type != GalleryType.Basic && model.Type != GalleryType.Drop)
                                {
                                    model.Type = GalleryType.Basic;
                                }

                                var gallery = await _database.AddGallery(model);
                                if (gallery != null)
                                {
                                    await _audit.LogAction(_identity.GetUserId(User), $"{_localizer["Audit_CreatedGallery"].Value} '{model?.Name}'", AuditSeverity.Debug);

                                    return Json(new { success = string.Equals(model?.Name, gallery?.Name, StringComparison.OrdinalIgnoreCase) });
                                }
                                else
                                {
                                    return Json(new { success = false, message = _localizer["Failed_Add_Gallery"].Value });
                                }
                            }
                            else
                            {
                                return Json(new { success = false, message = _localizer["Limit_Reached"].Value });
                            }
                        }
                        else
                        { 
                            return Json(new { success = false, message = _localizer["Name_Already_Exists"].Value });
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, $"{_localizer["Failed_Add_Gallery"].Value} - {ex?.Message}");
                    }
                }
                else
                { 
                    return Json(new { success = false, message = _localizer["Name_Cannot_Be_Blank"].Value });
                }
            }

            return Json(new { success = false });
        }

        [HttpPut]
        [RequiresRole(GalleryPermission = GalleryPermissions.Update)]
        public async Task<IActionResult> EditGallery(GalleryModel model)
        {
            if (_identity.IsValid(User))
            {
                if (!string.IsNullOrWhiteSpace(model?.Name))
                {
                    try
                    {
                        if (ProtectedValues.IsProtectedGalleryName(model.Name))
                        {
                            return Json(new { success = false, message = _localizer["Protected_Name"].Value });
                        }

                        var check = await _database.GetGallery(model.Id);
                        if (check == null || model.Id == check.Id)
                        {
                            var gallery = await _database.GetGallery(model.Id);
                            if (gallery != null && gallery.Type != GalleryType.Collection && _identity.CanEdit(User, GalleryPermissions.Update, gallery.Owner))
                            {
                                gallery.Name = model.Name;
                                gallery.SecretKey = model.SecretKey;
                                gallery.Type = model.Type;

                                if (gallery.Type != GalleryType.Basic && gallery.Type != GalleryType.Drop)
                                {
                                    gallery.Type = GalleryType.Basic;
                                }

                                gallery = await _database.EditGallery(gallery);
                                if (gallery != null)
                                {
                                    await _audit.LogAction(_identity.GetUserId(User), $"{_localizer["Audit_UpdatedGallery"].Value} '{model?.Name}'", AuditSeverity.Debug);
                                
                                    return Json(new { success = string.Equals(model?.Name, gallery?.Name, StringComparison.OrdinalIgnoreCase) });
                                }
                                else
                                {
                                    return Json(new { success = false, message = _localizer["Failed_Edit_Gallery"].Value });
                                }
                            }
                            else
                            {
                                return Json(new { success = false, message = _localizer["Failed_Edit_Gallery"].Value });
                            }
                        }
                        else
                        {
                            return Json(new { success = false, message = _localizer["Name_Already_Exists"].Value });
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, $"{_localizer["Failed_Edit_Gallery"].Value} - {ex?.Message}");
                    }
                }
                else
                {
                    return Json(new { success = false, message = _localizer["Name_Cannot_Be_Blank"].Value });
                }
            }

            return Json(new { success = false });
        }

        [HttpPost]
        [RequiresRole(CollectionPermission = CollectionPermissions.Create)]
        public async Task<IActionResult> AddCollection(GalleryModel model)
        {
            if (_identity.IsValid(User))
            {
                if (!string.IsNullOrWhiteSpace(model?.Name))
                {
                    try
                    {
                        if (ProtectedValues.IsProtectedGalleryName(model.Name))
                        {
                            return Json(new { success = false, message = _localizer["Protected_Name"].Value });
                        }

                        var userId = _identity.GetUserId(User);
                        var userGalleries = await _database.GetGalleries(userId);
                        
                        var collectionItems = userGalleries.Where(g => g.Type != GalleryType.Collection && model?.CollectionItems != null && model.CollectionItems.Any(id => g.Id == id)).ToList();
                        if (collectionItems == null || collectionItems.Count < 2)
                        {
                            return Json(new { success = false, message = _localizer["Collection_Not_Enough_Galleries"].Value });
                        }

                        var alreadyExists = userGalleries.Any(x => x.Name.Equals(model.Name, StringComparison.OrdinalIgnoreCase)) || ((await _database.GetGalleryId(model.Identifier)) != null);
                        if (!alreadyExists)
                        {
                            if (userGalleries.Count() < _identity.GetGalleryLimit(User) && await _database.GetGalleryCount() < await _settings.GetOrDefault(MemtlyConfiguration.Basic.MaxGalleryCount, 1000000))
                            {
                                model.Identifier = GalleryHelper.IsValidGalleryIdentifier(model.Identifier) ? model.Identifier : GalleryHelper.GenerateGalleryIdentifier();
                                model.Owner = userId;
                                model.Type = GalleryType.Collection;

                                var collection = await _database.AddGallery(model);
                                if (collection != null)
                                {
                                    foreach (var collectionItem in collectionItems)
                                    {
                                        await _database.AddCollection(new GalleryCollectionModel()
                                        {
                                            CollectionId = collection.Id,
                                            GalleryId = collectionItem.Id
                                        });
                                    }

                                    await _audit.LogAction(_identity.GetUserId(User), $"{_localizer["Audit_CreatedCollection"].Value} '{model?.Name}'", AuditSeverity.Debug);

                                    return Json(new { success = string.Equals(model?.Name, collection?.Name, StringComparison.OrdinalIgnoreCase) });
                                }
                                else
                                {
                                    return Json(new { success = false, message = _localizer["Failed_Add_Collection"].Value });
                                }
                            }
                            else
                            {
                                return Json(new { success = false, message = _localizer["Limit_Reached"].Value });
                            }
                        }
                        else
                        {
                            return Json(new { success = false, message = _localizer["Name_Already_Exists"].Value });
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, $"{_localizer["Failed_Add_Collection"].Value} - {ex?.Message}");
                    }
                }
                else
                {
                    return Json(new { success = false, message = _localizer["Name_Cannot_Be_Blank"].Value });
                }
            }

            return Json(new { success = false });
        }

        [HttpPut]
        [RequiresRole(CollectionPermission = CollectionPermissions.Update)]
        public async Task<IActionResult> EditCollection(GalleryModel model)
        {
            if (_identity.IsValid(User))
            {
                if (!string.IsNullOrWhiteSpace(model?.Name))
                {
                    try
                    {
                        if (ProtectedValues.IsProtectedGalleryName(model.Name))
                        {
                            return Json(new { success = false, message = _localizer["Protected_Name"].Value });
                        }

                        var check = await _database.GetGallery(model.Id);
                        if (check == null || model.Id == check.Id)
                        {
                            var collection = await _database.GetGallery(model.Id);
                            if (collection != null && collection.Type == GalleryType.Collection && _identity.CanEdit(User, CollectionPermissions.Update, collection.Owner))
                            {
                                var userId = _identity.GetUserId(User);
                                var userGalleries = await _database.GetGalleries(userId);

                                var collectionItems = userGalleries.Where(g => g.Type != GalleryType.Collection && model?.CollectionItems != null && model.CollectionItems.Any(id => g.Id == id)).ToList();
                                if (collectionItems == null || collectionItems.Count < 2)
                                {
                                    return Json(new { success = false, message = _localizer["Collection_Not_Enough_Galleries"].Value });
                                }

                                collection.Name = model.Name;
                                collection.SecretKey = model.SecretKey;
                                collection.Type = GalleryType.Collection;

                                collection = await _database.EditGallery(collection);
                                if (collection != null)
                                {
                                    var currentCollectionItems = await _database.GetCollections(userId, collection.Id);
                                    foreach (var collectionItem in currentCollectionItems.Where(c => !collectionItems.Any(ci => ci.Id == c.GalleryId)))
                                    {
                                        await _database.DeleteCollection(collectionItem);
                                    }

                                    foreach (var collectionItem in collectionItems.Where(c => !currentCollectionItems.Any(ci => ci.GalleryId == c.Id)))
                                    {
                                        await _database.AddCollection(new GalleryCollectionModel()
                                        {
                                            CollectionId = collection.Id,
                                            GalleryId = collectionItem.Id
                                        });
                                    }

                                    await _audit.LogAction(_identity.GetUserId(User), $"{_localizer["Audit_UpdatedCollection"].Value} '{model?.Name}'", AuditSeverity.Debug);

                                    return Json(new { success = string.Equals(model?.Name, collection?.Name, StringComparison.OrdinalIgnoreCase) });
                                }
                                else
                                {
                                    return Json(new { success = false, message = _localizer["Failed_Edit_Collection"].Value });
                                }
                            }
                            else
                            {
                                return Json(new { success = false, message = _localizer["Failed_Edit_Collection"].Value });
                            }
                        }
                        else
                        {
                            return Json(new { success = false, message = _localizer["Name_Already_Exists"].Value });
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, $"{_localizer["Failed_Edit_Collection"].Value} - {ex?.Message}");
                    }
                }
                else
                {
                    return Json(new { success = false, message = _localizer["Name_Cannot_Be_Blank"].Value });
                }
            }

            return Json(new { success = false });
        }

        [HttpPut]
        [RequiresRole(GalleryPermission = GalleryPermissions.Relink)]
        public async Task<IActionResult> RelinkGallery(GalleryModel model)
        {
            if (_identity.IsValid(User))
            {
                if (!string.IsNullOrWhiteSpace(model?.OwnerName))
                {
                    try
                    {
                        var gallery = await _database.GetGallery(model.Id);
                        if (gallery != null && _identity.CanEdit(User, GalleryPermissions.Relink, gallery.Owner))
                        {
                            var user = await _database.GetUserByUsername(model.OwnerName);
                            if (user != null)
                            {
                                var collections = await _database.GetCollectionsByGalleryId(gallery.Id);
                                if (collections != null && collections.Any())
                                {
                                    return Json(new { success = false, message = _localizer["Cannot_Relink_Collection_Member"].Value });
                                }

                                var originalOwner = gallery.OwnerName;

                                gallery.Owner = user.Id;
                                gallery.OwnerName = user.Username;

                                gallery = await _database.RelinkGallery(gallery);
                                if (gallery != null)
                                {
                                    await _audit.LogAction(_identity.GetUserId(User), $"{_localizer["Audit_RelinkedGallery"].Value} '{model?.Name}' - {originalOwner} > {user.Username}", AuditSeverity.Debug);

                                    return Json(new { success = string.Equals(model?.OwnerName, gallery?.OwnerName, StringComparison.OrdinalIgnoreCase) });
                                }
                                else
                                {
                                    return Json(new { success = false, message = _localizer["Gallery_Relink_Failed"].Value });
                                }
                            }
                            else
                            {
                                return Json(new { success = false, message = _localizer["User_Not_Found"].Value });
                            }
                        }
                        else
                        {
                            return Json(new { success = false, message = _localizer["Gallery_Relink_Failed"].Value });
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, $"{_localizer["Gallery_Relink_Failed"].Value} - {ex?.Message}");
                    }
                }
                else
                {
                    return Json(new { success = false, message = _localizer["Missing_Username"].Value });
                }
            }

            return Json(new { success = false });
        }

        [HttpPut]
        [RequiresRole(GalleryPermission = GalleryPermissions.Share)]
        public async Task<IActionResult> ShareGallery(int galleryId, List<GalleryShareModel> users)
        {
            if (_identity.IsValid(User))
            {
                try
                {
                    var gallery = await _database.GetGallery(galleryId);
                    if (gallery != null && _identity.CanEdit(User, GalleryPermissions.Share, gallery.Owner))
                    {
                        users = users.Where(u => u.UserId != gallery.Owner).ToList();

                        var shares = await _database.GetGalleryShareUsers(gallery.Id);

                        List<GalleryShareModel> usersToAdd;
                        List<GalleryShareModel> usersToRemove;

                        if (shares != null && shares.Any())
                        {
                            usersToAdd = users.Where(u => !shares.Any(sh => sh.UserId == u.UserId)).ToList();
                            usersToRemove = shares.Where(sh => !users.Any(u => u.UserId == sh.UserId)).ToList();
                        }
                        else
                        {
                            usersToAdd = users;
                            usersToRemove = new List<GalleryShareModel>();
                        }

                        foreach (var user in usersToAdd)
                        {
                            user.GalleryId = gallery.Id;
                            await _audit.LogAction(_identity.GetUserId(User), $"{_localizer["Audit_SharedGallery"].Value} '{user.UserName}'", AuditSeverity.Debug);
                            await _database.AddGalleryShare(user);
                        }

                        foreach (var user in usersToRemove)
                        {
                            await _audit.LogAction(_identity.GetUserId(User), $"{_localizer["Audit_UnSharedGallery"].Value} '{user.UserName}'", AuditSeverity.Debug);
                            await _database.DeleteGalleryShare(user);
                        }

                        return Json(new { success = true, added = usersToAdd?.Count ?? 0, removed = usersToRemove?.Count ?? 0 });
                    }
                    else
                    {
                        return Json(new { success = false, message = _localizer["Gallery_Share_Failed"].Value });
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, $"{_localizer["Gallery_Share_Failed"].Value} - {ex?.Message}");
                }
            }

            return Json(new { success = false });
        }

        [HttpDelete]
        [RequiresRole(GalleryPermission = GalleryPermissions.View)]
        public async Task<IActionResult> LeaveShare(int id)
        {
            if (_identity.IsValid(User))
            {
                try
                {
                    var galleryShare = await _database.GetGalleryShareRecord(_identity.GetUserId(User), id);
                    var gallery = await _database.GetGallery(id);

                    if (galleryShare != null && gallery != null)
                    {
                        await _audit.LogAction(_identity.GetUserId(User), $"{_localizer["Audit_Left_Share"].Value} '{gallery?.Name} ({gallery?.OwnerName})'", AuditSeverity.Warning);
                        await _database.DeleteGalleryShare(galleryShare);

                        return Json(new { success = true });
                    }
                    else
                    {
                        return Json(new { success = false, message = _localizer["Leave_Share_Failed"].Value });
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, $"{_localizer["Leave_Share_Failed"].Value} - {ex?.Message}");
                }
            }

            return Json(new { success = false });
        }

        [HttpDelete]
        [RequiresRole(GalleryPermission = GalleryPermissions.Wipe)]
        public async Task<IActionResult> WipeGallery(int id)
        {
            if (_identity.IsValid(User))
            {
                try
                {
                    var gallery = await _database.GetGallery(id);
                    if (gallery != null && gallery.Type != GalleryType.Collection && _identity.CanEdit(User, GalleryPermissions.Wipe, gallery.Owner))
                    {
                        var galleryDir = Path.Combine(UploadsDirectory, gallery.Identifier);
                        if (_fileHelper.DirectoryExists(galleryDir))
                        {
                            foreach (var photo in _fileHelper.GetFiles(galleryDir, "*.*", SearchOption.AllDirectories))
                            {
                                var thumbnail = Path.Combine(ThumbnailsDirectory, gallery.Identifier, $"{Path.GetFileNameWithoutExtension(photo)}.webp");
                                _fileHelper.DeleteFileIfExists(thumbnail);
                            }

                            _fileHelper.DeleteDirectoryIfExists(galleryDir);
                            _fileHelper.CreateDirectoryIfNotExists(galleryDir);

                            if (await _settings.GetOrDefault(MemtlyConfiguration.Alerts.DestructiveAction, true))
                            { 
                                await _notificationHelper.Send(_localizer["Destructive_Action_Performed"].Value, $"The destructive action 'Wipe' was performed on gallery '{gallery.Name}'.", _url.GenerateBaseUrl(HttpContext?.Request, "/Account"));
                            }
                        }
                            
                        await _audit.LogAction(_identity.GetUserId(User), $"{_localizer["Audit_WipedGallery"].Value} '{gallery?.Name}'", AuditSeverity.Warning);
                        await _database.WipeGallery(gallery);

                        return Json(new { success = true });
                    }
                    else
                    {
                        return Json(new { success = false, message = _localizer["Failed_Wipe_Gallery"].Value });
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, $"{_localizer["Failed_Wipe_Gallery"].Value} - {ex?.Message}");
                }
            }

            return Json(new { success = false });
        }

        [HttpDelete]
        [RequiresRole(GalleryPermission = GalleryPermissions.Wipe)]
        public async Task<IActionResult> WipeAllGalleries()
        {
            if (_identity.IsValid(User) && _identity.IsPrivilegedUser(User))
            {
                try
                {
                    if (_fileHelper.DirectoryExists(UploadsDirectory))
                    {
                        foreach (var gallery in _fileHelper.GetDirectories(UploadsDirectory, "*", SearchOption.TopDirectoryOnly))
                        {
                            _fileHelper.DeleteDirectoryIfExists(gallery);
                        }

                        foreach (var thumbnail in _fileHelper.GetFiles(ThumbnailsDirectory, "*.*", SearchOption.AllDirectories))
                        {
                            _fileHelper.DeleteFileIfExists(thumbnail);
                        }

                        _fileHelper.CreateDirectoryIfNotExists(Path.Combine(UploadsDirectory, "default"));

                        if (await _settings.GetOrDefault(MemtlyConfiguration.Alerts.DestructiveAction, true))
                        {
                            await _notificationHelper.Send(_localizer["Destructive_Action_Performed"].Value, $"The destructive action 'Wipe' was performed on all galleries'.", _url.GenerateBaseUrl(HttpContext?.Request, "/Account"));
                        }
                    }
                        
                    await _audit.LogAction(_identity.GetUserId(User), _localizer["Audit_WipeAllGalleries"].Value, AuditSeverity.Warning);
                    await _database.WipeAllGalleries();

                    return Json(new { success = true });
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, $"{_localizer["Failed_Wipe_Galleries"].Value} - {ex?.Message}");
                }
            }

            return Json(new { success = false });
        }

        [HttpDelete]
        [RequiresRole(DataPermission = DataPermissions.Wipe)]
        public async Task<IActionResult> WipeSystem()
        {
            if (_identity.IsValid(User) && _identity.IsPrivilegedUser(User))
            {
                try
                {
                    if (_fileHelper.DirectoryExists(UploadsDirectory))
                    {
                        foreach (var gallery in _fileHelper.GetDirectories(UploadsDirectory, "*", SearchOption.TopDirectoryOnly))
                        {
                            _fileHelper.DeleteDirectoryIfExists(gallery);
                        }

                        foreach (var thumbnail in _fileHelper.GetFiles(ThumbnailsDirectory, "*.*", SearchOption.AllDirectories))
                        {
                            _fileHelper.DeleteFileIfExists(thumbnail);
                        }

                        foreach (var custom_resource in _fileHelper.GetFiles(CustomResourcesDirectory, "*.*", SearchOption.AllDirectories))
                        {
                            _fileHelper.DeleteFileIfExists(custom_resource);
                        }

                        _fileHelper.CreateDirectoryIfNotExists(Path.Combine(UploadsDirectory, "default"));

                        if (await _settings.GetOrDefault(MemtlyConfiguration.Alerts.DestructiveAction, true))
                        {
                            await _notificationHelper.Send(_localizer["Destructive_Action_Performed"].Value, $"The destructive action 'Wipe' was performed on the system'.", _url.GenerateBaseUrl(HttpContext?.Request, "/Account"));
                        }
                    }

                    await _database.WipeSystem();
                    await _audit.LogAction(_identity.GetUserId(User), _localizer["Audit_WipeSystem"].Value, AuditSeverity.Warning);

                    return Json(new { success = true });
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, $"{_localizer["Failed_Wipe_System"].Value} - {ex?.Message}");
                }
            }

            return Json(new { success = false });
        }

        [HttpDelete]
        [RequiresRole(GalleryPermission = GalleryPermissions.Delete)]
        public async Task<IActionResult> DeleteGallery(int id)
        {
            if (_identity.IsValid(User))
            {
                try
                {
                    var gallery = await _database.GetGallery(id);
                    if (gallery != null && gallery.Type != GalleryType.Collection && _identity.CanEdit(User, GalleryPermissions.Delete, gallery.Owner))
                    {
                        if (gallery.Identifier.Equals(SystemGalleries.DefaultGallery, StringComparison.OrdinalIgnoreCase))
                        {
                            return Json(new { success = false, message = _localizer["Cannot_Delete_Default_Gallery"].Value });
                        }

                        var collections = await _database.GetCollectionsByGalleryId(gallery.Id);
                        if (collections != null && collections.Any())
                        {
                            return Json(new { success = false, message = _localizer["Cannot_Delete_Collection_Member"].Value });
                        }

                        var galleryDir = Path.Combine(UploadsDirectory, gallery.Identifier);
                        _fileHelper.DeleteDirectoryIfExists(galleryDir);

                        if (await _settings.GetOrDefault(MemtlyConfiguration.Alerts.DestructiveAction, true))
                        {
                            await _notificationHelper.Send(_localizer["Destructive_Action_Performed"].Value, $"{_localizer["Destructive_Action_Gallery"].Value} '{gallery.Name}'.", _url.GenerateBaseUrl(HttpContext?.Request, "/Account"));
                        }

                        await _audit.LogAction(_identity.GetUserId(User), $"{_localizer["Audit_DeletedGallery"].Value} '{gallery?.Name} ({gallery?.OwnerName})'", AuditSeverity.Warning);
                        await _database.DeleteGallery(gallery);

                        return Json(new { success = true });
                    }
                    else
                    {
                        return Json(new { success = false, message = _localizer["Failed_Delete_Gallery"].Value });
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, $"{_localizer["Failed_Delete_Gallery"].Value} - {ex?.Message}");
                }
            }

            return Json(new { success = false });
        }

        [HttpDelete]
        [RequiresRole(CollectionPermission = CollectionPermissions.Delete)]
        public async Task<IActionResult> DeleteCollection(int id)
        {
            if (_identity.IsValid(User))
            {
                try
                {
                    var collection = await _database.GetGallery(id);
                    if (collection != null && collection.Type == GalleryType.Collection && _identity.CanEdit(User, CollectionPermissions.Delete, collection.Owner))
                    {
                        if (await _settings.GetOrDefault(MemtlyConfiguration.Alerts.DestructiveAction, true))
                        {
                            await _notificationHelper.Send(_localizer["Destructive_Action_Performed"].Value, $"{_localizer["Destructive_Action_Collection"].Value} '{collection.Name}'.", _url.GenerateBaseUrl(HttpContext?.Request, "/Account"));
                        }

                        await _audit.LogAction(_identity.GetUserId(User), $"{_localizer["Audit_DeletedCollection"].Value} '{collection?.Name} ({collection?.OwnerName})'", AuditSeverity.Warning);
                        await _database.DeleteGallery(collection);

                        return Json(new { success = true });
                    }
                    else
                    {
                        return Json(new { success = false, message = _localizer["Failed_Delete_Collection"].Value });
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, $"{_localizer["Failed_Delete_Collection"].Value} - {ex?.Message}");
                }
            }

            return Json(new { success = false });
        }

        [HttpDelete]
        [RequiresRole(ReviewPermission = ReviewPermissions.Delete)]
        public async Task<IActionResult> DeletePhoto(int id)
        {
            if (_identity.IsValid(User))
            {
                try
                {
                    var photo = await _database.GetGalleryItem(id);
                    if (photo != null)
                    {
                        var gallery = await _database.GetGallery(photo.GalleryId);
                        if (gallery != null && (_identity.CanEdit(User, ReviewPermissions.Delete, gallery.Owner) || _identity.IsOwner(User, gallery.Owner) || _identity.IsOwner(User, photo.UserId)))
                        {
                            var galleryDir = Path.Combine(UploadsDirectory, gallery.Identifier);
                            var filePath = Path.Combine(galleryDir, photo.State == GalleryItemState.Pending ? "Pending" : string.Empty, photo.Title);
                            _fileHelper.DeleteFileIfExists(filePath);

                            var thumbnailDir = Path.Combine(ThumbnailsDirectory, gallery.Identifier);
                            var thubnailPath = Path.Combine(thumbnailDir, $"{Path.GetFileNameWithoutExtension(filePath)}.webp");
                            _fileHelper.DeleteFileIfExists(thubnailPath);

                            await _audit.LogAction(_identity.GetUserId(User), $"'{photo?.Title}' {_localizer["Audit_ItemDeletedInGallery"].Value} '{gallery?.Name}'", AuditSeverity.Warning);
                            await _database.DeleteGalleryItem(photo);

                            return Json(new { success = true });
                        }
                    }
                    else
                    {
                        return Json(new { success = false, message = _localizer["Failed_Delete_Gallery"].Value });
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, $"{_localizer["Failed_Delete_Gallery"].Value} - {ex?.Message}");
                }
            }

            return Json(new { success = false });
        }

        [HttpPost]
        [RequiresRole(UserPermission = UserPermissions.Create)]
        public async Task<IActionResult> AddUser(UserModel model)
        {
            if (_identity.IsValid(User) && _identity.IsPrivilegedUser(User))
            {
                if (string.IsNullOrWhiteSpace(model?.Username) || model.Username.Length == 0 || model.Username.Length > 20 || !Regex.IsMatch(model.Username, @"^[a-zA-Z0-9\-\s-_~]+$", RegexOptions.Compiled))
                {
                    return Json(new { success = false, message = _localizer["User_Invalid_Username"].Value });
                }
                else if (string.IsNullOrWhiteSpace(model?.Firstname) || model.Firstname.Length < 1 || model.Firstname.Length > 50)
                {
                    return Json(new { success = false, message = _localizer["User_Invalid_Firstname"].Value });
                }
                else if (string.IsNullOrWhiteSpace(model?.Lastname) || model.Lastname.Length < 1 || model.Lastname.Length > 50)
                {
                    return Json(new { success = false, message = _localizer["User_Invalid_Lastname"].Value });
                }
                else if (string.IsNullOrWhiteSpace(model?.Email) || model.Email.Length == 0 || model.Email.Length > 200 || !EmailValidationHelper.IsValid(model.Email))
                {
                    return Json(new { success = false, message = _localizer["User_Invalid_Email"].Value });
                }
                else if (string.IsNullOrWhiteSpace(model?.Password) || model.Password.Length < 8 || model.Password.Length > 500 || !PasswordHelper.IsValid(model.Password))
                {
                    return Json(new { success = false, message = _localizer["User_Invalid_Password"].Value });
                }
                else if (PasswordHelper.IsWeak(model.Password))
                {
                    return Json(new { success = false, message = _localizer["Weak_Password"].Value });
                }
                else if (string.IsNullOrWhiteSpace(model?.CPassword) || !model.CPassword.Equals(model.Password))
                {
                    return Json(new { success = false, message = _localizer["User_Invalid_Password"].Value });
                }
                else if (model?.Level == null)
                {
                    return Json(new { success = false, message = _localizer["User_Invalid_Level"].Value });
                }
                else if (model?.Tier == null)
                {
                    return Json(new { success = false, message = _localizer["User_Invalid_Tier"].Value });
                }
                else
                {
                    try
                    {
                        var check = await _database.GetUserByUsername(model.Username);
                        if (check == null)
                        {
                            model.Firstname = model.Firstname?.Trim();
                            model.Lastname = model.Lastname?.Trim();
                            model.Email = model.Email?.Trim();
                            model.Password = _encryption.Encrypt(model.Password, model.Username.ToLower());
                            model.CPassword = string.Empty;

                            if (model.Level != UserLevel.Paid)
                            {
                                model.Tier = PaidTier.None;
                            }

                            await _audit.LogAction(_identity.GetUserId(User), $"{_localizer["Audit_CreatedNewUser"].Value} '{model?.Username}'", AuditSeverity.Verbose);

                            return Json(new { success = string.Equals(model?.Username, (await _database.AddUser(model))?.Username, StringComparison.OrdinalIgnoreCase) });
                        }
                        else
                        {
                            return Json(new { success = false, message = _localizer["User_Username_Already_Exists"].Value });
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, $"{_localizer["Failed_Add_User"].Value} - {ex?.Message}");
                    }
                }
            }

            return Json(new { success = false, message = _localizer["Failed_Add_User"].Value });
        }

        [HttpPut]
        [RequiresRole(UserPermission = UserPermissions.Update)]
        public async Task<IActionResult> EditUser(UserModel model)
        {
            if (_identity.IsValid(User))
            {
                if (model?.Id != null)
                {
                    try
                    {
                        var user = await _database.GetUser(model.Id);
                        if (user != null && _identity.CanEdit(User, UserPermissions.Update, user.Id))
                        {
                            if (string.IsNullOrWhiteSpace(model?.Firstname) || model.Firstname.Length < 1 || model.Firstname.Length > 50)
                            {
                                return Json(new { success = false, message = _localizer["User_Invalid_Firstname"].Value });
                            }
                            else if (string.IsNullOrWhiteSpace(model?.Lastname) || model.Lastname.Length < 1 || model.Lastname.Length > 50)
                            {
                                return Json(new { success = false, message = _localizer["User_Invalid_Lastname"].Value });
                            }
                            else if (string.IsNullOrWhiteSpace(model?.Email) || model.Email.Length == 0 || model.Email.Length > 200 || !EmailValidationHelper.IsValid(model.Email))
                            {
                                return Json(new { success = false, message = _localizer["User_Invalid_Email"].Value });
                            }
                            else if (model?.Level == null)
                            {
                                return Json(new { success = false, message = _localizer["User_Invalid_Level"].Value });
                            }
                            else if (model?.Tier == null)
                            {
                                return Json(new { success = false, message = _localizer["User_Invalid_Tier"].Value });
                            }
                            else
                            {
                                user.Firstname = model.Firstname?.Trim();
                                user.Lastname = model.Lastname?.Trim();
                                user.Email = model.Email?.Trim();

                                if (_identity.IsPrivilegedUser(User) && _identity.GetUserPermissions(User).Users.HasFlag(UserPermissions.Change_Permissions_Level))
                                {
                                    if (user.Id == _identity.GetUserId(User) && (user.Level != model.Level || user.Tier != model.Tier))
                                    {
                                        return Json(new { success = false, message = _localizer["Cannot_Change_Current_User_Level_Tier"].Value });
                                    }
                                    else if (user.Level == UserLevel.Admin && model.Level != UserLevel.Admin)
                                    {
                                        var activeAdminCount = await _database.GetAdminCount(AccountState.Active);
                                        if (activeAdminCount <= 1)
                                        {
                                            return Json(new { success = false, message = _localizer["Cannot_Change_Only_Admin"].Value });
                                        }
                                    }

                                    user.Level = model.Level;
                                    user.Tier = model.Tier;
                                }

                                if (user.Level != UserLevel.Paid)
                                {
                                    user.Tier = PaidTier.None;
                                }

                                await _audit.LogAction(_identity.GetUserId(User), $"{_localizer["Audit_UpdatedUser"].Value} '{user?.Username}'", AuditSeverity.Verbose);

                                return Json(new { success = string.Equals(user?.Username, (await _database.EditUser(user))?.Username, StringComparison.OrdinalIgnoreCase) });
                            }
                        }
                        else
                        {
                            return Json(new { success = false, message = _localizer["Failed_Edit_User"].Value });
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, $"{_localizer["Failed_Edit_User"].Value} - {ex?.Message}");
                    }
                }
                else
                {
                    return Json(new { success = false, message = _localizer["Failed_Edit_User"].Value });
                }
            }

            return Json(new { success = false, message = _localizer["Failed_Edit_User"].Value });
        }

        [HttpPut]
        [RequiresRole(UserPermission = UserPermissions.Change_Password)]
        public async Task<IActionResult> ChangeUserPassword(UserModel model)
        {
            if (_identity.IsValid(User))
            {
                if (model?.Id != null && !string.IsNullOrWhiteSpace(model?.Password) && string.Equals(model.Password, model.CPassword))
                {
                    try
                    {
                        var user = await _database.GetUser(model.Id);
                        if (user != null && _identity.CanEdit(User, UserPermissions.Change_Password, user.Id))
                        {
                            if (string.IsNullOrWhiteSpace(model?.Password) || model.Password.Length < 8 || model.Password.Length > 500 || !PasswordHelper.IsValid(model.Password))
                            {
                                return Json(new { success = false, message = _localizer["User_Invalid_Password"].Value });
                            }
                            else if (PasswordHelper.IsWeak(model.Password))
                            {
                                return Json(new { success = false, message = _localizer["Weak_Password"].Value });
                            }
                            else if (string.IsNullOrWhiteSpace(model?.CPassword) || !model.CPassword.Equals(model.Password))
                            {
                                return Json(new { success = false, message = _localizer["User_Invalid_Password"].Value });
                            }
                            else
                            {
                                user.Password = _encryption.Encrypt(model.Password, user.Username.ToLower());

                                await _audit.LogAction(_identity.GetUserId(User), $"{_localizer["Audit_UpdatedUser"].Value} '{user?.Username}'", AuditSeverity.Verbose);

                                return Json(new { success = await _database.ChangePassword(user) });
                            }
                        }
                        else
                        {
                            return Json(new { success = false, message = _localizer["Failed_Edit_User"].Value });
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, $"{_localizer["Failed_Edit_User"].Value} - {ex?.Message}");
                    }
                }
                else
                {
                    return Json(new { success = false, message = _localizer["Failed_Edit_User"].Value });
                }
            }

            return Json(new { success = false, message = _localizer["Failed_Edit_User"].Value });
        }

        [HttpPut]
        [RequiresRole(UserPermission = UserPermissions.Freeze)]
        public async Task<IActionResult> FreezeUser(int id)
        {
            if (_identity.IsValid(User))
            {
                try
                {
                    var user = await _database.GetUser(id);
                    if (user != null && _identity.CanEdit(User, UserPermissions.Freeze, user.Id))
                    {
                        if (user.Id == _identity.GetUserId(User))
                        {
                            return Json(new { success = false, message = _localizer["Cannot_Deactivate_Current_User"].Value });
                        }
                        else if (user.Level == UserLevel.Admin)
                        {
                            var activeAdminCount = await _database.GetAdminCount(AccountState.Active);
                            if (activeAdminCount <= 1)
                            {
                                return Json(new { success = false, message = _localizer["Cannot_Deactivate_Only_Admin"].Value });
                            }
                        }

                        user.State = AccountState.Frozen;

                        await _audit.LogAction(_identity.GetUserId(User), $"{_localizer["Audit_FrozeUser"].Value} '{user?.Username}'", AuditSeverity.Information);

                        return Json(new { success = (await _database.EditUser(user))?.State == user.State });
                    }
                    else
                    {
                        return Json(new { success = false, message = _localizer["Failed_Edit_User"].Value });
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, $"{_localizer["Failed_Edit_User"].Value} - {ex?.Message}");
                }
            }

            return Json(new { success = false });
        }

        [HttpPut]
        [RequiresRole(UserPermission = UserPermissions.Freeze)]
        public async Task<IActionResult> UnfreezeUser(int id)
        {
            if (_identity.IsValid(User))
            {
                try
                {
                    var user = await _database.GetUser(id);
                    if (user != null && _identity.CanEdit(User, UserPermissions.Freeze, user.Id))
                    {
                        user.State = AccountState.Active;

                        await _audit.LogAction(_identity.GetUserId(User), $"{_localizer["Audit_UnfrozeUser"].Value} '{user?.Username}'", AuditSeverity.Information);

                        return Json(new { success = (await _database.EditUser(user))?.State == user.State });
                    }
                    else
                    {
                        return Json(new { success = false, message = _localizer["Failed_Edit_User"].Value });
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, $"{_localizer["Failed_Edit_User"].Value} - {ex?.Message}");
                }
            }

            return Json(new { success = false });
        }

        [HttpPut]
        [RequiresRole(UserPermission = UserPermissions.Freeze)]
        public async Task<IActionResult> ActivateUser(int id)
        {
            if (_identity.IsValid(User))
            {
                try
                {
                    var user = await _database.GetUser(id);
                    if (user != null && _identity.CanEdit(User, UserPermissions.Freeze, user.Id))
                    {
                        user.State = AccountState.Active;

                        await _database.SetUserSecret(user.Id, PasswordHelper.GenerateSecretCode());
                        await CreateDefaultUserGallery(user);

                        await _audit.LogAction(_identity.GetUserId(User), $"{_localizer["Audit_ActivateUser"].Value} '{user?.Username}'", AuditSeverity.Information);

                        return Json(new { success = (await _database.EditUser(user))?.State == user.State });
                    }
                    else
                    {
                        return Json(new { success = false, message = _localizer["Failed_Edit_User"].Value });
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, $"{_localizer["Failed_Edit_User"].Value} - {ex?.Message}");
                }
            }

            return Json(new { success = false });
        }

        [HttpDelete]
        [RequiresRole(UserPermission = UserPermissions.Delete)]
        public async Task<IActionResult> DeleteUser(int id)
        {
            if (_identity.IsValid(User))
            {
                try
                {
                    var user = await _database.GetUser(id);
                    if (user != null && _identity.CanEdit(User, UserPermissions.Delete, user.Id))
                    {
                        if (user.Id == _identity.GetUserId(User))
                        {
                            return Json(new { success = false, message = _localizer["Cannot_Deactivate_Current_User"].Value });
                        }
                        else if (user.Username.Equals(UserAccounts.AdminUser, StringComparison.OrdinalIgnoreCase))
                        {
                            return Json(new { success = false, message = _localizer["Cannot_Delete_Default_Admin"].Value });
                        }
                        else if (user.Level == UserLevel.Admin)
                        {
                            var activeAdminCount = await _database.GetAdminCount(AccountState.Active);
                            if (activeAdminCount <= 1)
                            {
                                return Json(new { success = false, message = _localizer["Cannot_Deactivate_Only_Admin"].Value });
                            }
                        }

                        var collections = await _database.GetCollections(user.Id);
                        foreach (var collection in collections)
                        {
                            await DeleteCollection(collection.Id);
                        }

                        var galleries = await _database.GetGalleries(user.Id);
                        foreach (var gallery in galleries)
                        {
                            await DeleteGallery(gallery.Id);
                        }

                        var customResources = await _database.GetCustomResources(user.Id);
                        foreach (var customResource in customResources)
                        {
                            await RemoveCustomResource(customResource.Id);
                        }

                        if (await _settings.GetOrDefault(MemtlyConfiguration.Alerts.DestructiveAction, true))
                        {
                            await _notificationHelper.Send(_localizer["Destructive_Action_Performed"].Value, $"The destructive action 'Delete' was performed on user '{user.Username}'.", _url.GenerateBaseUrl(HttpContext?.Request, "/Account"));
                        }

                        await _audit.LogAction(_identity.GetUserId(User), $"{_localizer["Audit_DeletedUser"].Value} '{user?.Username}'", AuditSeverity.Warning);
                        await _database.DeleteUser(user);

                        return Json(new { success = true });
                    }
                    else
                    {
                        return Json(new { success = false, message = _localizer["Failed_Delete_User"].Value });
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, $"{_localizer["Failed_Delete_User"].Value} - {ex?.Message}");
                }
            }

            return Json(new { success = false });
        }

        [HttpPut]
        [RequiresRole(SettingsPermission = SettingsPermissions.Update)]
        public async Task<IActionResult> UpdateSettings(List<UpdateSettingsModel> model)
        {
            return await UpdateSettings(model, null, SettingsPermissions.Update);
        }

        [HttpPut]
        [RequiresRole(SettingsPermission = SettingsPermissions.Collection_Update)]
        public async Task<IActionResult> UpdateCollectionSettings(List<UpdateSettingsModel> model, int collectionId)
        {
            return await UpdateSettings(model, collectionId, SettingsPermissions.Collection_Update);
        }

        [HttpPut]
        [RequiresRole(SettingsPermission = SettingsPermissions.Gallery_Update)]
        public async Task<IActionResult> UpdateGallerySettings(List<UpdateSettingsModel> model, int galleryId)
        {
            return await UpdateSettings(model, galleryId, SettingsPermissions.Gallery_Update);
        }

        [HttpDelete]
        [RequiresRole(SettingsPermission = SettingsPermissions.Gallery_Update)]
        public async Task<IActionResult> ResetGallerySettings(int galleryId)
        {
            return await ResetSettings(galleryId, SettingsPermissions.Gallery_Update);
        }

        [HttpDelete]
        [RequiresRole(SettingsPermission = SettingsPermissions.Collection_Update)]
        public async Task<IActionResult> ResetCollectionSettings(int galleryId)
        {
            return await ResetSettings(galleryId, SettingsPermissions.Collection_Update);
        }

        [HttpPost]
        [RequestTimeout("timeout_1h")]
        [RequiresRole(DataPermission = DataPermissions.Export)]
        public async Task<IActionResult> ExportBackup(ExportOptions options)
        {
            if (_identity.IsValid(User) && _identity.IsPrivilegedUser(User))
            {
                var exportDir = Path.Combine(TempDirectory, "Export");

                try
                {
                    if (_fileHelper.DirectoryExists(UploadsDirectory))
                    {
                        _fileHelper.CreateDirectoryIfNotExists(TempDirectory);
                        _fileHelper.DeleteDirectoryIfExists(exportDir);
                        _fileHelper.CreateDirectoryIfNotExists(exportDir);

                        var dbExport = Path.Combine(exportDir, $"Memtly.bak");

                        var exported = true;
                        //if (options.Database)
                        //{ 
                        //    exported = await _database.Export($"Data Source={dbExport}");
                        //}

                        if (exported)
                        {
                            var listing = new List<ZipListing>();

                            //if (options.Database)
                            //{
                            //    listing.Add(new ZipListing(exportDir, new string[] { dbExport }));
                            //}

                            if (options.Uploads)
                            {
                                listing.Add(new ZipListing(UploadsDirectory, Directory.GetFiles(UploadsDirectory, "*", SearchOption.AllDirectories), null, "Uploads.bak"));
                            }

                            if (options.Thumbnails)
                            {
                                listing.Add(new ZipListing(ThumbnailsDirectory, Directory.GetFiles(ThumbnailsDirectory, "*", SearchOption.AllDirectories), null, "Thumbnails.bak"));
                            }

                            if (options.CustomResources && _fileHelper.DirectoryExists(CustomResourcesDirectory))
                            {
                                listing.Add(new ZipListing(CustomResourcesDirectory, Directory.GetFiles(CustomResourcesDirectory, "*", SearchOption.AllDirectories), null, "CustomResources.bak"));
                            }

                            if (listing == null || listing.Count == 0)
                            {
                                Response.StatusCode = (int)HttpStatusCode.InternalServerError;
                                _logger.LogError($"{_localizer["Failed_Export"].Value} - ${_localizer["No_Export_Content"].Value}");
                                return Json(new { success = false, message = _localizer["No_Export_Content"].Value });
                            }

                            var response = await ZipFileResponse($"Memtly-{DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss")}.zip", listing);

                            _fileHelper.DeleteFileIfExists(dbExport);

                            await _audit.LogAction(_identity.GetUserId(User), _localizer["Audit_ExportedBackup"].Value, AuditSeverity.Information);

                            return response;
                        }
                    }
                }
                catch (Exception ex)
                {
                    Response.StatusCode = (int)HttpStatusCode.InternalServerError;
                    _logger.LogError(ex, $"{_localizer["Failed_Export"].Value} - {ex?.Message}");
                    return Json(new { success = false, message = ex?.Message ?? _localizer["Unexpected_Error_Occurred"].Value });
                }
                finally
                {
                    _fileHelper.DeleteDirectoryIfExists(exportDir);
                }
            }

            Response.StatusCode = (int)HttpStatusCode.InternalServerError;
            return Json(new { success = false, message = _localizer["Unexpected_Error_Occurred"].Value });
        }

        [HttpPost]
        [RequiresRole(DataPermission = DataPermissions.Import)]
        public async Task<IActionResult> ImportBackup()
        {
            var isDemoMode = await _settings.GetOrDefault(MemtlyConfiguration.IsDemoMode, false);
            if (isDemoMode)
            {
                return Json(new { success = false, message = _localizer["Feature_Unavailable_Demo_Mode"].Value });
            }

            if (_identity.IsValid(User) && _identity.IsPrivilegedUser(User))
            {
                var importDir = Path.Combine(TempDirectory, "Import");

                try
                {
                    var files = Request?.Form?.Files;
                    if (files != null && files.Count > 0)
                    {
                        foreach (IFormFile file in files)
                        {
                            var extension = Path.GetExtension(file.FileName)?.Trim('.');
                            if (string.Equals("zip", extension, StringComparison.OrdinalIgnoreCase))
                            {
                                _fileHelper.CreateDirectoryIfNotExists(TempDirectory);

                                var filePath = Path.Combine(TempDirectory, "Import.zip");
                                if (!string.IsNullOrWhiteSpace(filePath))
                                {
									await _fileHelper.SaveFile(file, filePath, FileMode.Create);

									_fileHelper.DeleteDirectoryIfExists(importDir);
                                    _fileHelper.CreateDirectoryIfNotExists(importDir);

                                    ZipFile.ExtractToDirectory(filePath, importDir, true);
                                    _fileHelper.DeleteFileIfExists(filePath);

                                    var uploadsZip = Path.Combine(importDir, "Uploads.bak");
                                    ZipFile.ExtractToDirectory(uploadsZip, UploadsDirectory, true);

                                    var thumbnailsZip = Path.Combine(importDir, "Thumbnails.bak");
                                    ZipFile.ExtractToDirectory(thumbnailsZip, ThumbnailsDirectory, true);

                                    var customResourcesZip = Path.Combine(importDir, "CustomResources.bak");
                                    if (_fileHelper.FileExists(customResourcesZip))
                                    {
                                        ZipFile.ExtractToDirectory(customResourcesZip, CustomResourcesDirectory, true);
                                    }

                                    //var dbImport = Path.Combine(importDir, "Memtly.bak");
                                    //var imported = await _database.Import($"Data Source={dbImport}");

                                    await _audit.LogAction(_identity.GetUserId(User), _localizer["Audit_ImportedBackup"].Value, AuditSeverity.Information);

                                    return Json(new { success = true });
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, $"{_localizer["Import_Failed"].Value} - {ex?.Message}");
                }
                finally
                {
                    _fileHelper.DeleteDirectoryIfExists(importDir);
                }
            }

            return Json(new { success = false });
        }

        [HttpPost]
        [RequiresRole(CustomResourcePermission = CustomResourcePermissions.Create)]
        public async Task<IActionResult> UploadCustomResource()
        {
            Response.StatusCode = (int)HttpStatusCode.BadRequest;

            if (_identity.IsValid(User))
            {
                try
                {
                    var files = Request?.Form?.Files;
                    if (files != null && files.Count > 0)
                    {
                        var userId = _identity.GetUserId(User);

                        var uploaded = 0;
                        var errors = new List<string>();
                        foreach (IFormFile file in files)
                        {
                            try
                            {
                                var title = Path.GetFileNameWithoutExtension(file.FileName);

                                var fileName = $"{CustomResourceHelper.GenerateCustomResourceIdentifier()}.{Path.GetExtension(file.FileName).Trim('.')}";
                                var filePath = Path.Combine(CustomResourcesDirectory, fileName);
                                if (string.IsNullOrWhiteSpace(filePath))
                                {
                                    continue;
                                }
                                else if (_fileHelper.FileExists(filePath))
                                {
                                    errors.Add($"{_localizer["File_Upload_Failed"].Value}. {_localizer["Filename_Already_Exists"].Value}");
                                }
                                else
                                {
                                    _fileHelper.CreateDirectoryIfNotExists(CustomResourcesDirectory);

                                    var isDemoMode = await _settings.GetOrDefault(MemtlyConfiguration.IsDemoMode, false);
                                    if (!isDemoMode)
                                    {
                                        await _fileHelper.SaveFile(file, filePath, FileMode.Create);
                                    }
                                    else
                                    {
                                        System.IO.File.Copy(Path.Combine(AssetsDirectory, $"DemoImage.png"), filePath, true);
                                    }

                                    try
                                    {
                                        var thumbnailPath = Path.Combine(ThumbnailsDirectory, SystemGalleries.CustomResources);

                                        _fileHelper.CreateDirectoryIfNotExists(ThumbnailsDirectory);
                                        _fileHelper.CreateDirectoryIfNotExists(thumbnailPath);

                                        var savePath = Path.Combine(thumbnailPath, $"{Path.GetFileNameWithoutExtension(filePath)}.webp");

                                        await _imageHelper.GenerateThumbnail(filePath, savePath, 720);
                                    }
                                    catch (Exception ex)
                                    {
                                        _logger.LogWarning(ex, $"{_localizer["Failed_To_Generate_Thumbnail"].Value} - '{filePath}' - {ex?.Message}");
                                    }

                                    var item = await _database.AddCustomResource(new CustomResourceModel()
                                    {
                                        Title = title,
                                        FileName = fileName,
                                        Owner = userId,
                                        OwnerName = User?.Identity?.Name ?? "Unknown"
                                    });

                                    if (item?.Id > 0)
                                    {
                                        uploaded++;
                                        await _audit.LogAction(_identity.GetUserId(User), $"{_localizer["Audit_CustomResourceUploaded"].Value} '{item?.FileName}'", AuditSeverity.Verbose);
                                    }
                                }
                            }
                            catch (Exception ex)
                            {
                                _logger.LogWarning(ex, $"{_localizer["Save_To_Custom_Resources_Failed"].Value} - {ex?.Message}");
                            }
                        }

                        Response.StatusCode = (int)HttpStatusCode.OK;

                        return Json(new { success = uploaded > 0, errors });
                    }
                    else
                    {
                        return Json(new { success = false, errors = new List<string>() { _localizer["No_Files_For_Upload"].Value } });
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, $"{_localizer["CustomResource_Upload_Failed"].Value} - {ex?.Message}");
                }
            }

            return Json(new { success = false });
        }

        [HttpPut]
        [RequiresRole(CustomResourcePermission = CustomResourcePermissions.Relink)]
        public async Task<IActionResult> RelinkCustomResource(CustomResourceModel model)
        {
            if (_identity.IsValid(User))
            {
                if (!string.IsNullOrWhiteSpace(model?.OwnerName))
                {
                    try
                    {
                        var resource = await _database.GetCustomResource(model.Id);
                        if (resource != null && _identity.CanEdit(User, CustomResourcePermissions.Relink, resource.Owner))
                        {
                            var user = await _database.GetUserByUsername(model.OwnerName);
                            if (user != null)
                            {
                                var originalOwner = resource.OwnerName;

                                resource.Owner = user.Id;
                                resource.OwnerName = user.Username;

                                resource = await _database.RelinkCustomResource(resource);
                                if (resource != null)
                                {
                                    await _audit.LogAction(_identity.GetUserId(User), $"{_localizer["Audit_RelinkedCustomResource"].Value} '{model?.OwnerName}' - {originalOwner} > {user.Username}", AuditSeverity.Debug);

                                    return Json(new { success = string.Equals(model?.OwnerName, resource?.OwnerName, StringComparison.OrdinalIgnoreCase) });
                                }
                                else
                                {
                                    return Json(new { success = false, message = _localizer["Custom_Resource_Relink_Failed"].Value });
                                }
                            }
                            else
                            {
                                return Json(new { success = false, message = _localizer["User_Not_Found"].Value });
                            }
                        }
                        else
                        {
                            return Json(new { success = false, message = _localizer["Custom_Resource_Relink_Failed"].Value });
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, $"{_localizer["Custom_Resource_Relink_Failed"].Value} - {ex?.Message}");
                    }
                }
                else
                {
                    return Json(new { success = false, message = _localizer["Missing_Username"].Value });
                }
            }

            return Json(new { success = false });
        }

        [HttpDelete]
        [RequiresRole(CustomResourcePermission = CustomResourcePermissions.Delete)]
        public async Task<IActionResult> RemoveCustomResource(int id)
        {
            Response.StatusCode = (int)HttpStatusCode.BadRequest;

            if (_identity.IsValid(User))
            {
                try
                {
                    var resource = await _database.GetCustomResource(id);
                    if (resource != null && _identity.CanEdit(User, CustomResourcePermissions.Delete, resource.Owner))
                    {
                        await _database.DeleteCustomResource(resource);

                        if (!string.IsNullOrWhiteSpace(resource.FileName))
                        { 
                            _fileHelper.DeleteFileIfExists(Path.Combine(CustomResourcesDirectory, resource.FileName));
                            _fileHelper.DeleteFileIfExists(Path.Combine(ThumbnailsDirectory, SystemGalleries.CustomResources, $"{Path.GetFileNameWithoutExtension(resource.FileName)}.webp"));
                        }

                        await _audit.LogAction(_identity.GetUserId(User), $"{_localizer["Audit_CustomResourceDeleted"].Value} '{resource?.FileName}'", AuditSeverity.Warning);

                        Response.StatusCode = (int)HttpStatusCode.OK;

                        return Json(new { success = true });
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, $"{_localizer["CustomResource_Delete_Failed"].Value} - {ex?.Message}");
                }
            }

            return Json(new { success = false });
        }

        [HttpDelete]
        [RequiresRole(CustomResourcePermission = CustomResourcePermissions.Delete)]
        public async Task<IActionResult> BulkRemoveCustomResource(int[] ids)
        {
            Response.StatusCode = (int)HttpStatusCode.BadRequest;

            if (_identity.IsValid(User))
            {
                var success = true;

                foreach (var id in ids)
                { 
                    try
                    {
                        var resource = await _database.GetCustomResource(id);
                        if (resource != null && _identity.CanEdit(User, CustomResourcePermissions.Delete, resource.Owner))
                        {
                            await _database.DeleteCustomResource(resource);

                            if (!string.IsNullOrWhiteSpace(resource.FileName))
                            {
                                _fileHelper.DeleteFileIfExists(Path.Combine(CustomResourcesDirectory, resource.FileName));
                                _fileHelper.DeleteFileIfExists(Path.Combine(ThumbnailsDirectory, SystemGalleries.CustomResources, $"{Path.GetFileNameWithoutExtension(resource.FileName)}.webp"));
                            }

                            await _audit.LogAction(_identity.GetUserId(User), $"{_localizer["Audit_CustomResourceDeleted"].Value} '{resource?.FileName}'", AuditSeverity.Warning);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, $"{_localizer["CustomResource_Delete_Failed"].Value} - {ex?.Message}");
                        success = false;
                    }
                }

                if (success) { 
                    Response.StatusCode = (int)HttpStatusCode.OK;
                    return Json(new { success });
                }
            }

            return Json(new { success = false });
        }

        [HttpGet]
        [RequiresRole(UserPermission = UserPermissions.Login)]
        [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
        public async Task<IActionResult> CheckAccountState()
        {
            Response.StatusCode = (int)HttpStatusCode.BadRequest;

            if (_identity.IsValid(User))
            {
                try
                {
                    var user = await _database.GetUser(_identity.GetUserId(User));
                    if (user != null && _identity.CanEdit(User, UserPermissions.Login, user.Id))
                    {
                        Response.StatusCode = (int)HttpStatusCode.OK;

                        return Json(new { active = user.State == AccountState.Active });
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, $"{_localizer["Check_Account_State_Failed"].Value} - {ex?.Message}");
                }
            }

            return Json(new { active = false });
        }

        [HttpPost]
        [RequiresRole(BackgroundWorkerPermissions = BackgroundWorkerPermissions.RequestInstantRun)]
        [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
        public async Task<IActionResult> RequestBackgroundWorker(BackgroundWorkerType type)
        {
            Response.StatusCode = (int)HttpStatusCode.BadRequest;

            if (_identity.IsValid(User) && _identity.IsPrivilegedUser(User))
            {
                try
                {
                    var user = await _database.GetUser(_identity.GetUserId(User));

                    if (type == BackgroundWorkerType.DirectoryScanner && user != null && _identity.CanEdit(User, BackgroundWorkerPermissions.RequestDirectoryScanner, user.Id))
                    {
                        Response.StatusCode = (int)HttpStatusCode.OK;

                        DirectoryScanner.NextExecutionTime = DateTime.Now;

                        return Json(new { success = true });
                    }
                    else if (type == BackgroundWorkerType.Cleanup && user != null && _identity.CanEdit(User, BackgroundWorkerPermissions.RequestCleanup, user.Id))
                    {
                        Response.StatusCode = (int)HttpStatusCode.OK;

                        CleanupService.NextExecutionTime = DateTime.Now;

                        return Json(new { success = true });
                    }
                    else if (type == BackgroundWorkerType.NotificationReport && user != null && _identity.CanEdit(User, BackgroundWorkerPermissions.RequestNotificationReport, user.Id))
                    {
                        Response.StatusCode = (int)HttpStatusCode.OK;

                        NotificationReport.NextExecutionTime = DateTime.Now;

                        return Json(new { success = true });
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, $"{_localizer["Request_Background_Worker_Failed"].Value} - {ex?.Message}");
                }
            }

            return Json(new { success = false });
        }

        private async Task<IActionResult> UpdateSettings(List<UpdateSettingsModel> model, int? galleryId, SettingsPermissions accessPermissions)
        {
            if (_identity.IsValid(User))
            {
                if (model != null && model.Count() > 0)
                {
                    try
                    {
                        var success = true;

                        GalleryModel? gallery = null;
                        if (galleryId != null)
                        {
                            gallery = await _database.GetGallery((int)galleryId);
                        }

                        if (_identity.CanEdit(User, accessPermissions, gallery?.Owner))
                        {
                            foreach (var m in model)
                            {
                                try
                                {
                                    var setting = await _database.SetSetting(new SettingModel()
                                    {
                                        Id = m.Key,
                                        Value = m.Value
                                    }, gallery?.Id);

                                    if (setting == null || (setting.Value ?? string.Empty) != (m.Value ?? string.Empty))
                                    {
                                        success = false;
                                    }
                                    else
                                    {
                                        await _audit.LogAction(_identity.GetUserId(User), $"{_localizer["Audit_SettingsUpdated"].Value} '{(!string.IsNullOrWhiteSpace(gallery?.Name) ? gallery.Name : "Gallery Defaults")}' - '{setting?.Id}'='{setting?.Value}'", AuditSeverity.Information);
                                    }
                                }
                                catch (Exception ex)
                                {
                                    _logger.LogError(ex, $"{_localizer["Failed_Update_Setting"].Value} - {ex?.Message}");
                                }
                            }
                        }

                        return Json(new { success = success });
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, $"{_localizer["Failed_Update_Setting"].Value} - {ex?.Message}");
                    }
                }
                else
                {
                    return Json(new { success = false, message = _localizer["Failed_Update_Setting"].Value });
                }
            }

            return Json(new { success = false });
        }

        private async Task<IActionResult> ResetSettings(int galleryId, SettingsPermissions accessPermissions)
        {
            if (galleryId > 0 && _identity.IsValid(User))
            {
                try
                {
                    var success = true;

                    GalleryModel? gallery = null;
                    if (galleryId != null)
                    {
                        gallery = await _database.GetGallery((int)galleryId);
                    }

                    if (_identity.CanEdit(User, accessPermissions, gallery?.Owner))
                    {
                        try
                        {
                            await _database.DeleteAllSettings(gallery?.Id);
                            await _audit.LogAction(_identity.GetUserId(User), $"{_localizer["Audit_SettingsUpdated"].Value} '{(!string.IsNullOrWhiteSpace(gallery?.Name) ? gallery.Name : "Gallery Defaults")}' - Settings Reset", AuditSeverity.Information);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError(ex, $"{_localizer["Failed_Update_Setting"].Value} - {ex?.Message}");
                        }
                    }

                    return Json(new { success = success });
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, $"{_localizer["Failed_Update_Setting"].Value} - {ex?.Message}");
                }
            }

            return Json(new { success = false });
        }

        private async Task<bool> SetUserClaims(HttpContext ctx, UserModel user)
        {
            try
            {
                var level = user.Level;
                if (user.Level == UserLevel.Basic || user.Level == UserLevel.Paid)
                {
                    level = user.PaidUntil != null && user.PaidUntil > DateTime.UtcNow ? UserLevel.Paid : UserLevel.Basic;
                }

                var claims = new List<Claim>
                {
                    new Claim(ClaimTypes.Sid, user.Id.ToString()),
                    new Claim(ClaimTypes.Name, user.Username.ToLower()),
                    new Claim(ClaimTypes.Role, $"{level.ToString()}|{user.Tier.ToString()}"),
                };

                var claimsIdentity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);

                var timeoutMins = await _settings.GetOrDefault(MemtlyConfiguration.Security.Sessions.TimeoutMins, 1440);
                var persistIdentity = await _settings.GetOrDefault(MemtlyConfiguration.Security.Sessions.PersistIdentity, false);
                await ctx.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(claimsIdentity), new AuthenticationProperties
                {
                    IsPersistent = persistIdentity,
                    ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(timeoutMins)
                });

                return true;
            }
            catch
            {
                return false;
            }
        }

        private async Task<bool> FailedLoginDetected(LoginModel model, UserModel user)
        {
            try
            {
                if (await _settings.GetOrDefault(MemtlyConfiguration.Alerts.FailedLogin, true))
                {
                    var ipAddress = Request.HttpContext.TryGetIpAddress();
                    var country = Request.HttpContext.TryGetCountry();

                    await _notificationHelper.Send("Invalid Login Detected", $"An invalid login attempt was made for account '{model?.Username}' from ip address '{ipAddress}' based in country '{country}'.", _url.GenerateBaseUrl(HttpContext?.Request, "/Account"));
                }

                var failedAttempts = await _database.IncrementLockoutCount(user.Id);
                if (failedAttempts >= await _settings.GetOrDefault(MemtlyConfiguration.Account.LockoutAttempts, 5))
                {
                    var timeout = await _settings.GetOrDefault(MemtlyConfiguration.Account.LockoutMins, 60);
                    await _database.SetLockout(user.Id, DateTime.UtcNow.AddMinutes(timeout));

                    if (await _settings.GetOrDefault(MemtlyConfiguration.Alerts.AccountLockout, true))
                    {
                        await _notificationHelper.Send("Account Lockout", $"Account '{model?.Username}' has been locked out for {timeout} minutes due to too many failed login attempts.", _url.GenerateBaseUrl(HttpContext?.Request, "/Account"));
                    }
                }

                await _audit.LogAction(user?.Id, _localizer["Audit_FailedLoginAttemptDetected"].Value, AuditSeverity.Warning);

                return true;
            }
            catch 
            {
                return false;
            }
        }

        private async Task<List<PhotoGallery>> GetPendingReviews(int? userId = null, int page = 1, int limit = 50)
        {
            var galleries = new List<PhotoGallery>();

            var items = await _database.GetGalleryItems(new GalleryItemSearch()
            {
                UserId = userId,
                ItemState = new GalleryItemStateFilter()
                {
                    Pending = userId != null ? ItemOwner.UserOnly : ItemOwner.All,
                    Approved = ItemOwner.None
                },
                Page = page,
                Limit = limit
            });

            if (items != null)
            {
                foreach (var galleryGroup in items.GroupBy(x => x.GalleryId))
                {
                    var gallery = await _database.GetGallery(galleryGroup.Key);
                    if (gallery != null)
                    {
                        galleries.Add(new PhotoGallery()
                        {
                            Gallery = gallery,
                            Images = galleryGroup?.Select(x => new PhotoGalleryImage()
                            {
                                Id = x.Id,
                                GalleryId = x.GalleryId,
                                Name = Path.GetFileName(x.Title),
                                UploadedBy = x.UploadedBy ?? "Unknown",
                                UploaderId = x.UserId,
                                UploaderEmailAddress = x.UploaderEmailAddress,
                                UploadDate = x.UploadedDate,
                                CaptureDate = x.DateTaken ?? x.UploadedDate,
                                ImagePath = $"/{Path.Combine(UploadsDirectory, gallery.Identifier).Remove(RootDirectory).Replace('\\', '/').TrimStart('/')}/Pending/{Uri.EscapeDataString(x.Title)}",
                                ThumbnailPath = $"/{Path.Combine(ThumbnailsDirectory, gallery.Identifier).Remove(RootDirectory).Replace('\\', '/').TrimStart('/')}/{Uri.EscapeDataString(Path.GetFileNameWithoutExtension(x.Title))}.webp",
                                FallbackImagePath = $"/_content/Memtly.Core/images/{(x.MediaType == MediaType.Video ? "BrokenVideo" : "BrokenImage")}.webp",
                                Orientation = x.Orientation,
                                MediaType = x.MediaType,
                                State = x.State
                            })?.ToList(),
                            ItemsPerPage = int.MaxValue,
                        });
                    }
                }
            }

            return galleries;
        }

        private async Task<GalleryModel?> CreateDefaultUserGallery(UserModel user)
        {
            GalleryModel? gallery = null;

            if (user != null)
            { 
                try
                {
                    gallery = await _database.AddGallery(new GalleryModel()
                    {
                        Identifier = GalleryHelper.GenerateGalleryIdentifier(),
                        Name = SystemGalleries.DefaultGallery,
                        SecretKey = PasswordHelper.GenerateGallerySecretKey(),
                        Owner = user.Id,
                        Type = GalleryType.Basic
                    });
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, $"Failed to create '{SystemGalleries.DefaultGallery}' gallery for user '{user.Username}'");
                }
            }

            return gallery;
        }
    }
}