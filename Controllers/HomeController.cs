using System.Diagnostics;
using LocalDiskBrowser.Models;
using Microsoft.AspNetCore.Mvc;

namespace LocalDiskBrowser.Controllers
{
    public class HomeController : Controller
    {
        private readonly ILogger<HomeController> _logger;

        public HomeController(ILogger<HomeController> logger)
        {
            _logger = logger;
        }

        public IActionResult Index()
        {
            return View();
        }

        public IActionResult Editor()
        {
            return View();
        }

        public IActionResult Privacy()
        {
            return View();
        }

        // Anonymous on purpose: an error while rendering the login page would otherwise redirect to the login page
        // again, forever (the URL grows until IIS answers 404.15).
        [Microsoft.AspNetCore.Authorization.AllowAnonymous]
        [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
        public IActionResult Error()
        {
            return View(new ErrorViewModel { RequestId = Activity.Current?.Id ?? HttpContext.TraceIdentifier });
        }
    }
}
