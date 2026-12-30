using Memtly.Core.Attributes;
using Memtly.Core.Constants;
using Memtly.Core.Enums;
using Memtly.Core.Helpers;
using Memtly.Core.Helpers.Database;
using Memtly.Core.Models.Database;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Memtly.Core.UnitTests.Tests.Helpers
{
    public class RequiresSecretKeyAttributeTests
    {
        private readonly IDatabaseHelper _database = Substitute.For<IDatabaseHelper>();
        private readonly IEncryptionHelper _encryption = Substitute.For<IEncryptionHelper>();
        private readonly ISettingsHelper _settings = Substitute.For<ISettingsHelper>();

        private const string KeyedIdentifier = "unit_test_keyed";
        private const string KeyedSecret = "unit-test-secret";
        private const string EncryptedSecret = "unit-test-encrypted-secret";

        [SetUp]
        public void Setup()
        {
            _database.GetGalleryId(KeyedIdentifier).Returns(Task.FromResult<int?>(5));
            _database.GetGalleryIdByName("all").Returns(Task.FromResult<int?>(0));
            _database.GetGallery(5).Returns(Task.FromResult<GalleryModel?>(new GalleryModel
            {
                Id = 5,
                Identifier = KeyedIdentifier,
                Name = "Unit Test Keyed",
                SecretKey = KeyedSecret,
                Type = GalleryType.Basic
            }));
            _database.GetGallery(0).Returns(Task.FromResult<GalleryModel?>(new GalleryModel
            {
                Id = 0,
                Identifier = SystemGalleries.AllGallery,
                Name = "All",
                SecretKey = null,
                Type = GalleryType.All
            }));

            _encryption.IsEncryptionEnabled().Returns(true);
            _encryption.Encrypt(KeyedSecret).Returns(EncryptedSecret);
        }

        [Test]
        public void RequiresSecretKey_MalformedEncryptionFlag_RefusesAccess()
        {
            var filterContext = RunAttribute($"?identifier={KeyedIdentifier}&enc=x");

            Assert.That(filterContext.Result, Is.InstanceOf<RedirectToActionResult>());

            var redirect = (RedirectToActionResult)filterContext.Result!;
            Assert.That(redirect.ActionName, Is.EqualTo("Index"));
            Assert.That(redirect.ControllerName, Is.EqualTo("Error"));
            Assert.That(redirect.RouteValues["Reason"], Is.EqualTo(ErrorCode.InvalidSecretKey));
        }

        [Test]
        public void RequiresSecretKey_DuplicateIdentifierWithAllGallery_RefusesKeylessAccess()
        {
            var filterContext = RunAttribute($"?identifier={KeyedIdentifier}&identifier={KeyedIdentifier}&id=all");

            Assert.That(filterContext.Result, Is.InstanceOf<RedirectResult>());
            Assert.That(((RedirectResult)filterContext.Result!).Url, Is.EqualTo($"/Gallery/Login?identifier={KeyedIdentifier}"));
        }

        [Test]
        public void RequiresSecretKey_DuplicateEncryptionFlag_RefusesAccess()
        {
            var filterContext = RunAttribute($"?identifier={KeyedIdentifier}&enc=true&enc=x&key=wrong-key");

            Assert.That(filterContext.Result, Is.InstanceOf<RedirectToActionResult>());

            var redirect = (RedirectToActionResult)filterContext.Result!;
            Assert.That(redirect.ControllerName, Is.EqualTo("Error"));
            Assert.That(redirect.RouteValues["Reason"], Is.EqualTo(ErrorCode.InvalidSecretKey));
        }

        [Test]
        public void RequiresSecretKey_ValidationFailure_RefusesAccess()
        {
            _database.GetGalleryId("failing").Returns(Task.FromResult<int?>(6));
            _database.GetGallery(6).Returns(Task.FromException<GalleryModel?>(new InvalidOperationException("unit-test-failure")));

            var filterContext = RunAttribute("?identifier=failing");

            Assert.That(filterContext.Result, Is.InstanceOf<RedirectToActionResult>());

            var redirect = (RedirectToActionResult)filterContext.Result!;
            Assert.That(redirect.ControllerName, Is.EqualTo("Error"));
            Assert.That(redirect.RouteValues["Reason"], Is.EqualTo(ErrorCode.UnexpectedError));
        }

        [Test]
        public void RequiresSecretKey_MissingKey_RedirectsToLogin()
        {
            var filterContext = RunAttribute($"?identifier={KeyedIdentifier}");

            Assert.That(filterContext.Result, Is.InstanceOf<RedirectResult>());
            Assert.That(((RedirectResult)filterContext.Result!).Url, Is.EqualTo($"/Gallery/Login?identifier={KeyedIdentifier}"));
        }

        [Test]
        public void RequiresSecretKey_InvalidSecretKey_RefusesAccess()
        {
            var filterContext = RunAttribute($"?identifier={KeyedIdentifier}&enc=true&key=wrong-key");

            Assert.That(filterContext.Result, Is.InstanceOf<RedirectToActionResult>());

            var redirect = (RedirectToActionResult)filterContext.Result!;
            Assert.That(redirect.ControllerName, Is.EqualTo("Error"));
            Assert.That(redirect.RouteValues["Reason"], Is.EqualTo(ErrorCode.InvalidSecretKey));
        }

        [Test]
        public void RequiresSecretKey_ValidSecretKey_AllowsAccess()
        {
            var filterContext = RunAttribute($"?identifier={KeyedIdentifier}&enc=true&key={EncryptedSecret}");

            Assert.That(filterContext.Result, Is.Null);
        }

        [Test]
        public void RequiresSecretKey_PlaintextKeyWithEncryptionEnabled_RedirectsToEncryptedKey()
        {
            var filterContext = RunAttribute($"?identifier={KeyedIdentifier}&key={KeyedSecret}");

            Assert.That(filterContext.Result, Is.InstanceOf<RedirectResult>());

            var url = ((RedirectResult)filterContext.Result!).Url;
            Assert.That(url, Does.StartWith("/Gallery?"));
            Assert.That(url, Does.Contain($"key={EncryptedSecret}"));
            Assert.That(url, Does.Contain("enc=true"));
        }

        [Test]
        public void RequiresSecretKey_GalleryWithoutSecretKey_AllowsAccess()
        {
            var filterContext = RunAttribute("?id=all");

            Assert.That(filterContext.Result, Is.InstanceOf<RedirectToActionResult>());

            var redirect = (RedirectToActionResult)filterContext.Result!;
            Assert.That(redirect.ActionName, Is.EqualTo("Index"));
            Assert.That(redirect.ControllerName, Is.EqualTo("Error"));
            Assert.That(redirect.RouteValues["Reason"], Is.EqualTo(ErrorCode.UnexpectedError));
        }

        [Test]
        public void RequiresSecretKey_MissingDatabaseHelper_RefusesAccess()
        {
            var filterContext = RunAttribute($"?identifier={KeyedIdentifier}", withDatabase: false);

            Assert.That(filterContext.Result, Is.InstanceOf<RedirectToActionResult>());

            var redirect = (RedirectToActionResult)filterContext.Result!;
            Assert.That(redirect.ActionName, Is.EqualTo("Index"));
            Assert.That(redirect.ControllerName, Is.EqualTo("Error"));
            Assert.That(redirect.RouteValues["Reason"], Is.EqualTo(ErrorCode.UnexpectedError));
        }

        [Test]
        public void RequiresSecretKey_MissingEncryptionHelper_RefusesAccess()
        {
            var filterContext = RunAttribute($"?identifier={KeyedIdentifier}&enc=true&key={EncryptedSecret}", withEncryption: false);

            Assert.That(filterContext.Result, Is.InstanceOf<RedirectToActionResult>());

            var redirect = (RedirectToActionResult)filterContext.Result!;
            Assert.That(redirect.ActionName, Is.EqualTo("Index"));
            Assert.That(redirect.ControllerName, Is.EqualTo("Error"));
            Assert.That(redirect.RouteValues["Reason"], Is.EqualTo(ErrorCode.UnexpectedError));
        }

        [Test]
        public void RequiresSecretKey_MissingUrlHelper_RefusesAccess()
        {
            var filterContext = RunAttribute($"?identifier={KeyedIdentifier}&enc=true&key={EncryptedSecret}", withUrlHelper: false);

            Assert.That(filterContext.Result, Is.InstanceOf<RedirectToActionResult>());

            var redirect = (RedirectToActionResult)filterContext.Result!;
            Assert.That(redirect.ActionName, Is.EqualTo("Index"));
            Assert.That(redirect.ControllerName, Is.EqualTo("Error"));
            Assert.That(redirect.RouteValues["Reason"], Is.EqualTo(ErrorCode.UnexpectedError));
        }

        [Test]
        public void RequiresSecretKey_UnloadableGallery_RefusesAccess()
        {
            _database.GetGallery(5).Returns(Task.FromResult<GalleryModel?>(null));

            var filterContext = RunAttribute($"?identifier={KeyedIdentifier}&enc=true&key={EncryptedSecret}");

            Assert.That(filterContext.Result, Is.InstanceOf<RedirectToActionResult>());

            var redirect = (RedirectToActionResult)filterContext.Result!;
            Assert.That(redirect.ActionName, Is.EqualTo("Index"));
            Assert.That(redirect.ControllerName, Is.EqualTo("Error"));
            Assert.That(redirect.RouteValues["Reason"], Is.EqualTo(ErrorCode.InvalidGalleryId));
        }

        [Test]
        public void RequiresSecretKey_UncomputableSecretKey_RefusesAccess()
        {
            _database.GetGalleryId("unit_test_uncomputable").Returns(Task.FromResult<int?>(7));
            _database.GetGallery(7).Returns(Task.FromResult<GalleryModel?>(new GalleryModel
            {
                Id = 7,
                Identifier = "unit_test_uncomputable",
                Name = "Unit Test Uncomputable",
                SecretKey = "unit-test-uncomputable-secret",
                Type = GalleryType.Basic
            }));
            _encryption.Encrypt("unit-test-uncomputable-secret").Returns(string.Empty);

            var filterContext = RunAttribute($"?identifier=unit_test_uncomputable&enc=true&key=any-key");

            Assert.That(filterContext.Result, Is.InstanceOf<RedirectToActionResult>());

            var redirect = (RedirectToActionResult)filterContext.Result!;
            Assert.That(redirect.ActionName, Is.EqualTo("Index"));
            Assert.That(redirect.ControllerName, Is.EqualTo("Error"));
            Assert.That(redirect.RouteValues["Reason"], Is.EqualTo(ErrorCode.InvalidSecretKey));
        }

        private ActionExecutingContext RunAttribute(string queryString, bool withDatabase = true, bool withEncryption = true, bool withUrlHelper = true)
        {
            var serviceCollection = new ServiceCollection();

            if (withDatabase)
            {
                serviceCollection.AddSingleton(_database);
            }

            if (withEncryption)
            {
                serviceCollection.AddSingleton<IEncryptionHelper>(_encryption);
            }

            if (withUrlHelper)
            {
                serviceCollection.AddSingleton<Memtly.Core.Helpers.IUrlHelper>(new Memtly.Core.Helpers.UrlHelper(_settings));
            }

            var services = serviceCollection.BuildServiceProvider();

            var httpContext = new DefaultHttpContext
            {
                RequestServices = services
            };
            httpContext.Request.QueryString = new QueryString(queryString);

            var actionContext = new ActionContext(httpContext, new RouteData(), Substitute.For<ActionDescriptor>());
            var filterContext = new ActionExecutingContext(actionContext, new List<IFilterMetadata>(), new Dictionary<string, object>(), null);

            new RequiresSecretKeyAttribute().OnActionExecuting(filterContext);

            return filterContext;
        }
    }
}