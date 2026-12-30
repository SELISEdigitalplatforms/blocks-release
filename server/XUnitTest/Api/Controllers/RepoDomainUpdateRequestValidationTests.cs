using System.Linq;
using System.Text.Json;
using Devops.DomainService.Deployment.Models.Request;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.ModelBinding.Validation;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace XUnitTest.Api.Controllers
{
    /// <summary>
    /// ASP.NET Core's own model validation of the repo-update body, which a host (this Api, or the OS Api through the
    /// driver) runs before any action code. With nullable reference types on, a property typed <c>string</c> is
    /// implicitly required, so the optional single domain must be <c>string?</c>: otherwise a body that sends only
    /// the list is refused with a 400 before the service sees it.
    /// </summary>
    public class RepoDomainUpdateRequestValidationTests
    {
        private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

        private static ModelStateDictionary Validate(string json)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddControllers();
            using var provider = services.BuildServiceProvider();

            var request = JsonSerializer.Deserialize<RepoDomainUpdateRequest>(json, Web);
            var actionContext = new ActionContext(new DefaultHttpContext { RequestServices = provider }, new RouteData(), new ActionDescriptor());
            provider.GetRequiredService<IObjectModelValidator>().Validate(actionContext, validationState: null, prefix: string.Empty, model: request);
            return actionContext.ModelState;
        }

        private static string Errors(ModelStateDictionary state) =>
            string.Join("; ", state.Where(e => e.Value!.Errors.Count > 0).Select(e => $"{e.Key}: {e.Value!.Errors[0].ErrorMessage}"));

        [Fact]
        public void A_body_with_only_the_list_passes_model_validation()
        {
            // The body the OS "Custom domain" dialog sends.
            var state = Validate("""
                {"projectEnv":"dev","repoWithDomains":[{"repoId":"r1","repoUrl":"https://github.com/o/r",
                  "customDeploymentDomains":["https://a.example.com","https://b.example.com"]}]}
                """);

            state.IsValid.Should().BeTrue(Errors(state));
        }

        [Fact]
        public void A_body_with_an_empty_list_passes_model_validation()
        {
            var state = Validate("""
                {"projectEnv":"dev","repoWithDomains":[{"repoId":"r1","repoUrl":"https://github.com/o/r","customDeploymentDomains":[]}]}
                """);

            state.IsValid.Should().BeTrue(Errors(state));
        }

        [Fact]
        public void A_body_with_only_the_single_domain_still_passes_model_validation()
        {
            var state = Validate("""
                {"projectEnv":"dev","repoWithDomains":[{"repoId":"r1","repoUrl":"https://github.com/o/r","customDeploymentDomain":"https://a.example.com"}]}
                """);

            state.IsValid.Should().BeTrue(Errors(state));
        }
    }
}
