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
            var request = filterContext.HttpContext.Request;
            var services = filterContext.HttpContext.RequestServices;

            try
            {
                var databaseHelper = services.GetService<IDatabaseHelper>();
                var urlHelper = services.GetService<Helpers.IUrlHelper>();
                var encryptionHelper = services.GetService<IEncryptionHelper>();

                if (databaseHelper == null || urlHelper == null || encryptionHelper == null)
                {
                    filterContext.Result = new RedirectToActionResult("Index", "Error", new { Reason = ErrorCode.UnexpectedError }, false);
                    return;
                }

                var galleryIdentifier = urlHelper.ExtractQueryValue(request, "identifier", null)?.ToLower();
                if (string.IsNullOrWhiteSpace(galleryIdentifier))
                {
                    filterContext.Result = new RedirectToActionResult("Index", "Error", new { Reason = ErrorCode.UnexpectedError }, false);
                    return;
                }

                var galleryId = databaseHelper.GetGalleryId(galleryIdentifier).Result;
                if (galleryId == null)
                {
                    filterContext.Result = new RedirectToActionResult("Index", "Error", new { Reason = ErrorCode.InvalidGalleryId }, false);
                    return;
                }

                var gallery = databaseHelper.GetGallery(galleryId.Value).Result;
                if (gallery == null)
                {
                    filterContext.Result = new RedirectToActionResult("Index", "Error", new { Reason = ErrorCode.InvalidGalleryId }, false);
                    return;
                }

                var key = urlHelper.ExtractQueryValue(request, "key", string.Empty);
                var enc = urlHelper.ExtractQueryValue(request, "enc", "false")!.ToLower();

                if (!bool.TryParse(enc, out var isEncrypted))
                {
                    filterContext.Result = new RedirectToActionResult("Index", "Error", new { Reason = ErrorCode.InvalidSecretKey }, false);
                    return;
                }

                if (!isEncrypted && !string.IsNullOrWhiteSpace(key) && encryptionHelper.IsEncryptionEnabled())
                {
                    var queryString = HttpUtility.ParseQueryString(request.QueryString.ToString());
                    queryString.Set("enc", "true");
                    queryString.Set("key", encryptionHelper.Encrypt(key));

                    filterContext.Result = new RedirectResult($"/Gallery?{queryString.ToString()}");
                    return;
                }

                if (!string.IsNullOrWhiteSpace(gallery.SecretKey))
                {
                    if (string.IsNullOrWhiteSpace(key))
                    {
                        filterContext.Result = new RedirectResult($"/Gallery/Login?identifier={gallery.Identifier}");
                        return;
                    }

                    var secretKey = encryptionHelper.IsEncryptionEnabled() ? encryptionHelper.Encrypt(gallery.SecretKey) : gallery.SecretKey;
                    if (string.IsNullOrWhiteSpace(secretKey))
                    {
                        filterContext.Result = new RedirectToActionResult("Index", "Error", new { Reason = ErrorCode.InvalidSecretKey }, false);
                        return;
                    }

                    if (!string.Equals(secretKey, key))
                    {
                        filterContext.Result = new RedirectToActionResult("Index", "Error", new { Reason = ErrorCode.InvalidSecretKey }, false);
                        return;
                    }
                }
            }
            catch (Exception ex)
            {
                var logger = services.GetService<ILogger<RequiresSecretKeyAttribute>>();
                if (logger != null)
                {
                    logger.LogError(ex, $"Failed to validate secure key - {ex?.Message}");
                }

                filterContext.Result = new RedirectToActionResult("Index", "Error", new { Reason = ErrorCode.UnexpectedError }, false);
            }
        }
    }
}