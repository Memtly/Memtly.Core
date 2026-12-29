using System.Web;
using Memtly.Core.Constants;
using Memtly.Core.Helpers;
using Memtly.Core.Helpers.Database;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Memtly.Core.Attributes
{
    public class RequiresSecretKeyAttribute : ActionFilterAttribute
    {
        public override void OnActionExecuting(ActionExecutingContext filterContext)
        {
            try
            {
                int? galleryId = null;

                var request = filterContext.HttpContext.Request;
                var databaseHelper = filterContext.HttpContext.RequestServices.GetService<IDatabaseHelper>();
                var urlHelper = filterContext.HttpContext.RequestServices.GetService<Helpers.IUrlHelper>();

                if (databaseHelper != null)
                {
                    var galleryIdentifier = urlHelper!.ExtractQueryValue(request, "identifier", null)?.ToLower();
                    if (!string.IsNullOrWhiteSpace(galleryIdentifier))
                    {
                        galleryId = databaseHelper.GetGalleryId(galleryIdentifier).Result;
                    }

                    if (galleryId == null)
                    {
                        var galleryName = urlHelper!.ExtractQueryValue(request, "id", null)?.ToLower() ?? SystemGalleries.DefaultGallery.ToLower();
                        if (!string.IsNullOrWhiteSpace(galleryName))
                        { 
                            galleryId = (databaseHelper?.GetGalleryIdByName(galleryName)?.Result) ?? 1;
                        }
                    }

                    if (galleryId != null)
                    { 
                        var gallery = databaseHelper?.GetGallery(galleryId.Value).Result;
                        if (gallery != null)
                        { 
                            var encryptionHelper = filterContext.HttpContext.RequestServices.GetService<IEncryptionHelper>();
                            if (encryptionHelper != null)
                            {
                                var key = urlHelper!.ExtractQueryValue(request, "key", string.Empty);
                                var enc = urlHelper!.ExtractQueryValue(request, "enc", "false")!.ToLower();

                                if (!bool.TryParse(enc, out var isEncrypted))
                                {
                                    var logger = filterContext.HttpContext.RequestServices.GetService<ILogger<RequiresSecretKeyAttribute>>();
                                    if (logger != null)
                                    {
                                        logger.LogWarning($"A request was made to an endpoint with an invalid encryption flag");
                                    }

                                    filterContext.Result = new RedirectToActionResult("Index", "Error", new { Reason = ErrorCode.InvalidSecretKey }, false);
                                }
                                else if (!isEncrypted && !string.IsNullOrWhiteSpace(key) && encryptionHelper.IsEncryptionEnabled())
                                {
                                    var queryString = HttpUtility.ParseQueryString(request.QueryString.ToString());
                                    queryString.Set("enc", "true");
                                    queryString.Set("key", encryptionHelper.Encrypt(key));

                                    filterContext.Result = new RedirectResult($"/Gallery?{queryString.ToString()}");
                                }
                                else if (!string.IsNullOrWhiteSpace(gallery.SecretKey))
                                {
                                    if (!string.IsNullOrWhiteSpace(key))
                                    {
                                        var secretKey = encryptionHelper.IsEncryptionEnabled() ? encryptionHelper.Encrypt(gallery.SecretKey) : gallery.SecretKey;
                                        if (!string.IsNullOrWhiteSpace(secretKey) && !string.Equals(secretKey, key))
                                        {
                                            var logger = filterContext.HttpContext.RequestServices.GetService<ILogger<RequiresSecretKeyAttribute>>();
                                            if (logger != null)
                                            {
                                                logger.LogWarning($"A request was made to an endpoint with an invalid secret key");
                                            }

                                            filterContext.Result = new RedirectToActionResult("Index", "Error", new { Reason = ErrorCode.InvalidSecretKey }, false);
                                        }
                                    }
                                    else
                                    {
                                        filterContext.Result = new RedirectResult($"/Gallery/Login?identifier={gallery.Identifier}");
                                    }
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                var logger = filterContext.HttpContext.RequestServices.GetService<ILogger<RequiresSecretKeyAttribute>>();
                if (logger != null)
                {
                    logger.LogError(ex, $"Failed to validate secure key - {ex?.Message}");
                }

                filterContext.Result = new RedirectToActionResult("Index", "Error", new { Reason = ErrorCode.UnexpectedError }, false);
            }
        }
    }
}