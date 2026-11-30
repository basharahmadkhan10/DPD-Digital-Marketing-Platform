using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using DPDDigitalMarketing.Models;
using DPDDigitalMarketing.ViewModels;
using DPDDigitalMarketing.Services;

namespace DPDDigitalMarketing.Controllers
{

    public class AccountController : Controller
    {
        private readonly UserManager<ApplicationUser> _userManager;
        private readonly SignInManager<ApplicationUser> _signInManager;
        private readonly RoleManager<IdentityRole> _roleManager;
        private readonly IMongoDbService _mongoService;

        public AccountController(
            UserManager<ApplicationUser> userManager,
            SignInManager<ApplicationUser> signInManager,
            RoleManager<IdentityRole> roleManager,
            IMongoDbService mongoService)
        {
            _userManager = userManager;
            _signInManager = signInManager;
            _roleManager = roleManager;
            _mongoService = mongoService;
        }

        [HttpGet]
        public IActionResult Login(string? returnUrl = null)
        {
            ViewData["ReturnUrl"] = returnUrl;
            return View(new LoginViewModel { ReturnUrl = returnUrl });
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Login(LoginViewModel model)
        {
            if (!ModelState.IsValid)
            {
                return View(model);
            }

            var normalizedEmail = (model.Email ?? "").Trim().ToLowerInvariant();

            // 1. Authoritative check directly from MongoDB Atlas
            var atlasDoc = await _mongoService.FindUserByEmailAsync(normalizedEmail);
            var user = await _userManager.FindByEmailAsync(normalizedEmail);

            // If user does NOT exist in MongoDB Atlas (e.g. was deleted from Atlas):
            if (atlasDoc == null)
            {
                // Purge any stale user remaining in local SQLite cache
                if (user != null)
                {
                    await _userManager.DeleteAsync(user);
                }
                ModelState.AddModelError(string.Empty, "Invalid login credentials. User not found.");
                return View(model);
            }

            // 2. User exists in Atlas -> ensure local Identity store is synced with Atlas credentials
            if (user == null)
            {
                var email = atlasDoc.GetValue("email", normalizedEmail).AsString.Trim().ToLowerInvariant();
                var restored = new ApplicationUser
                {
                    Id = atlasDoc.GetValue("userId", Guid.NewGuid().ToString()).AsString,
                    UserName = atlasDoc.GetValue("userName", email).AsString,
                    Email = email,
                    NormalizedEmail = email.ToUpperInvariant(),
                    NormalizedUserName = atlasDoc.GetValue("userName", email).AsString.ToUpperInvariant(),
                    FullName = atlasDoc.GetValue("fullName", "").AsString,
                    PasswordHash = atlasDoc.GetValue("passwordHash", "").AsString,
                    SecurityStamp = atlasDoc.GetValue("securityStamp", Guid.NewGuid().ToString()).AsString,
                    ConcurrencyStamp = atlasDoc.GetValue("concurrencyStamp", Guid.NewGuid().ToString()).AsString,
                    CreatedAt = atlasDoc.GetValue("createdAt", DateTime.UtcNow).ToUniversalTime()
                };

                var cr = await _userManager.CreateAsync(restored);
                if (cr.Succeeded)
                {
                    var role = atlasDoc.GetValue("role", "Customer").AsString;
                    if (!await _roleManager.RoleExistsAsync(role))
                    {
                        await _roleManager.CreateAsync(new IdentityRole(role));
                    }
                    await _userManager.AddToRoleAsync(restored, role);
                    user = restored;
                }
            }
            else
            {
                // Sync password hash if updated directly in Atlas
                var atlasHash = atlasDoc.GetValue("passwordHash", "").AsString;
                if (!string.IsNullOrEmpty(atlasHash) && user.PasswordHash != atlasHash)
                {
                    user.PasswordHash = atlasHash;
                    user.SecurityStamp = atlasDoc.GetValue("securityStamp", user.SecurityStamp ?? Guid.NewGuid().ToString()).AsString;
                    await _userManager.UpdateAsync(user);
                }
            }

            if (user == null)
            {
                ModelState.AddModelError(string.Empty, "Invalid login credentials. User not found.");
                return View(model);
            }

            var result = await _signInManager.PasswordSignInAsync(user.UserName!, model.Password, model.RememberMe, lockoutOnFailure: false);

            if (result.Succeeded)
            {
                HttpContext.Session.Remove("DPD_Unlocked_Products");
                HttpContext.Session.SetString("Customer_Email", user.Email ?? "");
                TempData["SuccessMessage"] = $"Welcome back, {user.FullName ?? user.UserName}!";
                if (!string.IsNullOrEmpty(model.ReturnUrl) && Url.IsLocalUrl(model.ReturnUrl))
                {
                    return Redirect(model.ReturnUrl);
                }
                return RedirectToAction("Index", "Home");
            }

            ModelState.AddModelError(string.Empty, "Invalid login attempt. Please check your password.");
            return View(model);
        }

        [HttpGet]
        public IActionResult Register(string? returnUrl = null)
        {
            ViewData["ReturnUrl"] = returnUrl;
            return View(new RegisterViewModel());
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Register(RegisterViewModel model, string? returnUrl = null)
        {
            ViewData["ReturnUrl"] = returnUrl;

            if (!ModelState.IsValid)
            {
                return View(model);
            }

            var normalizedEmail = (model.Email ?? "").Trim().ToLowerInvariant();
            var existingUser = await _userManager.FindByEmailAsync(normalizedEmail);
            var existingAtlasUser = await _mongoService.FindUserByEmailAsync(normalizedEmail);
            if (existingUser != null || existingAtlasUser != null)
            {
                ModelState.AddModelError(string.Empty, "An account with this email address already exists. Please log in instead.");
                return View(model);
            }

            var user = new ApplicationUser
            {
                UserName = normalizedEmail,
                Email = normalizedEmail,
                FullName = model.FullName,
                CreatedAt = DateTime.UtcNow
            };

            var result = await _userManager.CreateAsync(user, model.Password);

            if (result.Succeeded)
            {

                var roleName = model.Role == "Admin" ? "Admin" : "Customer";
                if (!await _roleManager.RoleExistsAsync(roleName))
                {
                    await _roleManager.CreateAsync(new IdentityRole(roleName));
                }
                await _userManager.AddToRoleAsync(user, roleName);

                await _signInManager.SignInAsync(user, isPersistent: false);
                HttpContext.Session.Remove("DPD_Unlocked_Products");
                HttpContext.Session.SetString("Customer_Email", user.Email ?? "");
                TempData["SuccessMessage"] = "Account created successfully! Welcome to DPD Portal.";

                // Persist user account with full credentials into MongoDB Atlas
                await _mongoService.SaveUserAsync(user, roleName);

                if (!string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl))
                {
                    return Redirect(returnUrl);
                }
                return RedirectToAction("Index", "Home");
            }

            foreach (var error in result.Errors)
            {
                ModelState.AddModelError(string.Empty, error.Description);
            }

            return View(model);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Logout()
        {
            await _signInManager.SignOutAsync();
            HttpContext.Session.Clear();
            TempData["SuccessMessage"] = "You have been logged out successfully.";
            return RedirectToAction("Index", "Home");
        }

        [HttpGet]
        public IActionResult AccessDenied()
        {
            return View();
        }
    }
}
