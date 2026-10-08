#region Using

using System.Security.Claims;
using app_ocr_ai_models.Extensions;
using app_ocr_ai_models.Models.AccountViewModels;
using app_ocr_ai_models.Services;
using app_ocr_ai_models.Utils;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;

#endregion

namespace app_ocr_ai_models.Controllers
{
    [Authorize]
    [Route("[controller]/[action]")]
    [Layout("_AuthLayout")]
    public class AccountController : Controller
    {
        private readonly IEmailSender _emailSender;
        private readonly ILogger _logger;
        private readonly SignInManager<IdentityUser> _signInManager;
        private readonly UserManager<IdentityUser> _userManager;


        [TempData]
        public string ErrorMessage { get; set; }

        private readonly app_ocr_ai_models.Services.Seguridad.ILoginSaludsaService? _loginSaludsa;
        private readonly Microsoft.Extensions.Configuration.IConfiguration? _config;
        private readonly app_ocr_ai_models.Services.Seguridad.IntentosIngreso? _intentos;
        private readonly app_ocr_ai_models.Services.Seguridad.BitacoraSeguridadService? _bitacora;

        public AccountController(UserManager<IdentityUser> userManager, SignInManager<IdentityUser> signInManager, IEmailSender emailSender, ILogger<AccountController> logger,
                                 app_ocr_ai_models.Services.Seguridad.ILoginSaludsaService? loginSaludsa = null,
                                 Microsoft.Extensions.Configuration.IConfiguration? config = null,
                                 app_ocr_ai_models.Services.Seguridad.IntentosIngreso? intentos = null,
                                 app_ocr_ai_models.Services.Seguridad.BitacoraSeguridadService? bitacora = null)
        {
            _loginSaludsa = loginSaludsa; _config = config; _intentos = intentos; _bitacora = bitacora;
            _userManager = userManager;
            _signInManager = signInManager;
            _emailSender = emailSender;
            _logger = logger;
        }

        [HttpGet]
        [AllowAnonymous]
        public async Task<IActionResult> Login(string returnUrl = null)
        {
            // Clear the existing external cookie to ensure a clean login process
            await HttpContext.SignOutAsync(IdentityConstants.ExternalScheme);

            ViewData["ReturnUrl"] = returnUrl;
            ViewBag.LoginSaludsa = _loginSaludsa?.Habilitado == true;
            return View();
        }

        [HttpPost]
        [AllowAnonymous]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Login(LoginViewModel model, string returnUrl = null)
        {
            ViewData["ReturnUrl"] = returnUrl;
            ViewBag.LoginSaludsa = _loginSaludsa?.Habilitado == true;
            // Apagado el ingreso de Salud, se sigue entrando con un correo, como siempre.
            if (_loginSaludsa?.Habilitado != true && !new System.ComponentModel.DataAnnotations.EmailAddressAttribute().IsValid(model?.Email))
                ModelState.AddModelError(nameof(LoginViewModel.Email), "The Email field is not a valid e-mail address.");

            // Con el ingreso de Salud encendido, el usuario de red (o su correo de Salud)
            // se valida contra Armonix, como en Genia. Una cuenta con otro dominio sigue
            // entrando con su contraseña de Nexus: es la de emergencia si el AD no contesta.
            if (ModelState.IsValid && _loginSaludsa?.Habilitado == true && EsUsuarioDeSalud(model.Email))
                return await LoginSaludsaAsync(model, returnUrl);

            if (ModelState.IsValid)
            {
                // This doesn't count login failures towards account lockout
                // To enable password failures to trigger account lockout, set lockoutOnFailure: true
                var result = await _signInManager.PasswordSignInAsync(model.Email, model.Password, model.RememberMe, lockoutOnFailure: false);
                if (result.Succeeded)
                {
                    _logger.LogInformation("User logged in.");
                    this.TempData["Mensaje"] = $"{Mensaje.MessaggeOK}| Bienvenido {User.Identity?.Name}";
                    return RedirectToLocal(returnUrl);
                }
                if (result.RequiresTwoFactor)
                {
                    return RedirectToAction(nameof(LoginWith2fa), new
                    {
                        returnUrl,
                        model.RememberMe
                    });
                }
                if (result.IsLockedOut)
                {
                    _logger.LogWarning("User account locked out.");
                    return RedirectToAction(nameof(Lockout));
                }
                ModelState.AddModelError(string.Empty, "Invalid login attempt.");
                return View(model);
            }

            // If we got this far, something failed, redisplay form
            return View(model);
        }

        private static bool EsUsuarioDeSalud(string? usuario)
        {
            var u = (usuario ?? string.Empty).Trim();
            return !u.Contains('@') || u.EndsWith("@saludsa.com.ec", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Entrar con el usuario de red. La cuenta de Nexus la registra antes el administrador,
        /// buscando a la persona en el directorio (Seguridad › Usuarios) y dándole un rol. Los de
        /// Autenticacion:Saludsa:Administradores se crean al entrar como Administrador de
        /// arranque, para que alguien pueda registrar a los demás.
        ///
        /// Primero se mira lo que Nexus ya sabe (que la cuenta exista, esté activa y tenga rol):
        /// a quien no tiene acceso no se le manda la contraseña a ninguna parte ni se le gastan
        /// intentos de su cuenta de red. A la pantalla le llega siempre el mismo mensaje, para no
        /// decir qué cuentas existen; el motivo real queda en la bitácora.
        /// </summary>
        private async Task<IActionResult> LoginSaludsaAsync(LoginViewModel model, string? returnUrl)
        {
            const string Rechazo = "Usuario o contraseña incorrectos, o su usuario no tiene acceso a Nexus.";
            const string Entidad = "Usuario";
            var usuario = app_ocr_ai_models.Services.Seguridad.LoginSaludsaService.Normalizar(model.Email);
            var ip = app_ocr_ai_models.Services.Seguridad.IntentosIngreso.IpDe(HttpContext);

            async Task<IActionResult> Rechazar(string motivo, bool cuenta = true)
            {
                if (cuenta) _intentos?.Fallo(usuario, ip);
                if (_bitacora != null)
                    await _bitacora.RegistrarAsync(app_ocr_ai_models.Services.Seguridad.AccionSeguridad.IngresoRechazado,
                                                   Entidad, usuario, new { motivo }, usuario);
                ModelState.AddModelError(string.Empty, Rechazo);
                return View(model);
            }

            if (_intentos?.Bloqueado(usuario, ip) == true)
            {
                if (_bitacora != null)
                    await _bitacora.RegistrarAsync(app_ocr_ai_models.Services.Seguridad.AccionSeguridad.IngresoEnEspera, Entidad, usuario, null, usuario);
                ModelState.AddModelError(string.Empty, "Demasiados intentos fallidos. Espere 15 minutos e inténtelo de nuevo.");
                return View(model);
            }

            var arranque = (_config?["Autenticacion:Saludsa:Administradores"] ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(app_ocr_ai_models.Services.Seguridad.LoginSaludsaService.Normalizar);
            var esArranque = arranque.Contains(usuario, StringComparer.OrdinalIgnoreCase);

            var correo = $"{usuario}@saludsa.com.ec";
            var user = await _userManager.FindByNameAsync(usuario) ?? await _userManager.FindByEmailAsync(correo);
            if (user == null && !esArranque) return await Rechazar("no está registrado en Nexus");
            if (user != null && await _userManager.IsLockedOutAsync(user)) return await Rechazar("su cuenta de Nexus está desactivada");
            if (user != null && !esArranque && (await _userManager.GetRolesAsync(user)).Count == 0) return await Rechazar("no tiene rol en Nexus");

            app_ocr_ai_models.Services.Seguridad.ValidacionSaludsa v;
            try { v = await _loginSaludsa!.ValidarAsync(usuario, model.Password, HttpContext.RequestAborted); }
            catch (InvalidOperationException ex)
            {
                // El servicio no contestó: no es culpa de la persona y no cuenta como intento.
                ModelState.AddModelError(string.Empty, ex.Message);
                return View(model);
            }
            if (!v.Valida) return await Rechazar(v.Motivo ?? "credenciales rechazadas");
            var persona = v.Persona!;

            if (user == null)
            {
                // Solo el administrador de arranque se crea al entrar: alguien tiene que poder registrar a los demás.
                user = new IdentityUser { UserName = usuario, Email = correo, EmailConfirmed = true };
                var creado = await _userManager.CreateAsync(user);
                if (!creado.Succeeded) return await Rechazar("no se pudo crear la cuenta de arranque", cuenta: false);
                if (_bitacora != null)
                    await _bitacora.RegistrarAsync(app_ocr_ai_models.Services.Seguridad.AccionSeguridad.AltaUsuario, Entidad, usuario,
                                                   new { origen = "administrador de arranque" }, usuario);
            }

            // El nombre completo de Salud, para enseñarlo en pantalla y en la bitácora.
            var claims = await _userManager.GetClaimsAsync(user);
            var viejo = claims.FirstOrDefault(c => c.Type == app_ocr_ai_models.Services.Seguridad.SeguridadNexus.ClaimNombre);
            var traeNombre = !string.Equals(persona.NombreCompleto, persona.Usuario, StringComparison.OrdinalIgnoreCase);
            if (traeNombre && viejo?.Value != persona.NombreCompleto)
            {
                if (viejo != null) await _userManager.RemoveClaimAsync(user, viejo);
                await _userManager.AddClaimAsync(user, new Claim(app_ocr_ai_models.Services.Seguridad.SeguridadNexus.ClaimNombre, persona.NombreCompleto));
            }

            if (esArranque
                && !await _userManager.IsInRoleAsync(user, app_ocr_ai_models.Services.Seguridad.AccesoCasos.RolAdministrador))
                await _userManager.AddToRoleAsync(user, app_ocr_ai_models.Services.Seguridad.AccesoCasos.RolAdministrador);

            _intentos?.Exito(usuario);
            await _signInManager.SignInAsync(user, isPersistent: false);
            _logger.LogInformation("Ingreso con usuario de Salud: {Usuario}.", usuario);
            if (_bitacora != null)
                await _bitacora.RegistrarAsync(app_ocr_ai_models.Services.Seguridad.AccionSeguridad.Ingreso, Entidad, usuario, null, usuario);
            this.TempData["Mensaje"] = $"{Mensaje.MessaggeOK}| Bienvenido {(traeNombre ? persona.NombreCompleto : viejo?.Value ?? persona.Usuario)}";
            return RedirectToLocal(returnUrl);
        }

        [HttpGet]
        [AllowAnonymous]
        public async Task<IActionResult> LoginWith2fa(bool rememberMe, string returnUrl = null)
        {
            // Ensure the user has gone through the username & password screen first
            var user = await _signInManager.GetTwoFactorAuthenticationUserAsync();

            if (user == null)
            {
                throw new ApplicationException($"Unable to load two-factor authentication user.");
            }

            var model = new LoginWith2faViewModel
            {
                RememberMe = rememberMe
            };
            ViewData["ReturnUrl"] = returnUrl;

            return View(model);
        }

        [HttpPost]
        [AllowAnonymous]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> LoginWith2fa(LoginWith2faViewModel model, bool rememberMe, string returnUrl = null)
        {
            if (!ModelState.IsValid)
            {
                return View(model);
            }

            var user = await _signInManager.GetTwoFactorAuthenticationUserAsync();
            if (user == null)
            {
                throw new ApplicationException($"Unable to load user with ID '{_userManager.GetUserId(User)}'.");
            }

            var authenticatorCode = model.TwoFactorCode.Replace(" ", string.Empty).Replace("-", string.Empty);

            var result = await _signInManager.TwoFactorAuthenticatorSignInAsync(authenticatorCode, rememberMe, model.RememberMachine);

            if (result.Succeeded)
            {
                _logger.LogInformation("User with ID {UserId} logged in with 2fa.", user.Id);
                return RedirectToLocal(returnUrl);
            }
            if (result.IsLockedOut)
            {
                _logger.LogWarning("User with ID {UserId} account locked out.", user.Id);
                return RedirectToAction(nameof(Lockout));
            }
            _logger.LogWarning("Invalid authenticator code entered for user with ID {UserId}.", user.Id);
            ModelState.AddModelError(string.Empty, "Invalid authenticator code.");
            return View();
        }

        [HttpGet]
        [AllowAnonymous]
        public async Task<IActionResult> LoginWithRecoveryCode(string returnUrl = null)
        {
            // Ensure the user has gone through the username & password screen first
            var user = await _signInManager.GetTwoFactorAuthenticationUserAsync();
            if (user == null)
            {
                throw new ApplicationException($"Unable to load two-factor authentication user.");
            }

            ViewData["ReturnUrl"] = returnUrl;

            return View();
        }

        [HttpPost]
        [AllowAnonymous]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> LoginWithRecoveryCode(LoginWithRecoveryCodeViewModel model, string returnUrl = null)
        {
            if (!ModelState.IsValid)
            {
                return View(model);
            }

            var user = await _signInManager.GetTwoFactorAuthenticationUserAsync();
            if (user == null)
            {
                throw new ApplicationException($"Unable to load two-factor authentication user.");
            }

            var recoveryCode = model.RecoveryCode.Replace(" ", string.Empty);

            var result = await _signInManager.TwoFactorRecoveryCodeSignInAsync(recoveryCode);

            if (result.Succeeded)
            {
                _logger.LogInformation("User with ID {UserId} logged in with a recovery code.", user.Id);
                return RedirectToLocal(returnUrl);
            }
            if (result.IsLockedOut)
            {
                _logger.LogWarning("User with ID {UserId} account locked out.", user.Id);
                return RedirectToAction(nameof(Lockout));
            }
            _logger.LogWarning("Invalid recovery code entered for user with ID {UserId}", user.Id);
            ModelState.AddModelError(string.Empty, "Invalid recovery code entered.");
            return View();
        }

        [HttpGet]
        [AllowAnonymous]
        public IActionResult Lockout()
        {
            return View();
        }

        // Nexus no tiene autorregistro: las cuentas las crea el Administrador en Usuarios.
        [HttpGet]
        [AllowAnonymous]
        public IActionResult Register(string returnUrl = null) => NotFound();

        [HttpPost]
        [AllowAnonymous]
        [ValidateAntiForgeryToken]
        public IActionResult Register(RegisterViewModel model, string returnUrl = null) => NotFound();

        [HttpGet]
        public async Task<IActionResult> Logout()
        {
            await _signInManager.SignOutAsync();
            _logger.LogInformation("User logged out.");
            return RedirectToAction(nameof(AccountController.Login), "Account");
        }

        [HttpPost]
        [AllowAnonymous]
        [ValidateAntiForgeryToken]
        public IActionResult ExternalLogin(string provider, string returnUrl = null)
        {
            // Request a redirect to the external login provider.
            var redirectUrl = Url.Action(nameof(ExternalLoginCallback), "Account", new
            {
                returnUrl
            });
            var properties = _signInManager.ConfigureExternalAuthenticationProperties(provider, redirectUrl);
            return Challenge(properties, provider);
        }

        [HttpGet]
        [AllowAnonymous]
        public async Task<IActionResult> ExternalLoginCallback(string returnUrl = null, string remoteError = null)
        {
            if (remoteError != null)
            {
                ErrorMessage = $"Error from external provider: {remoteError}";
                return RedirectToAction(nameof(Login));
            }
            var info = await _signInManager.GetExternalLoginInfoAsync();
            if (info == null)
            {
                return RedirectToAction(nameof(Login));
            }

            // Sign in the user with this external login provider if the user already has a login.
            var result = await _signInManager.ExternalLoginSignInAsync(info.LoginProvider, info.ProviderKey, isPersistent: false, bypassTwoFactor: true);
            if (result.Succeeded)
            {
                _logger.LogInformation("User logged in with {Name} provider.", info.LoginProvider);
                return RedirectToLocal(returnUrl);
            }
            if (result.IsLockedOut)
            {
                return RedirectToAction(nameof(Lockout));
            }
            // If the user does not have an account, then ask the user to create an account.
            ViewData["ReturnUrl"] = returnUrl;
            ViewData["LoginProvider"] = info.LoginProvider;
            var email = info.Principal.FindFirstValue(ClaimTypes.Email);
            return View("ExternalLogin", new ExternalLoginViewModel
            {
                Email = email
            });
        }

        [HttpPost]
        [AllowAnonymous]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> ExternalLoginConfirmation(ExternalLoginViewModel model, string returnUrl = null)
        {
            if (ModelState.IsValid)
            {
                // Get the information about the user from the external login provider
                var info = await _signInManager.GetExternalLoginInfoAsync();
                if (info == null)
                {
                    throw new ApplicationException("Error loading external login information during confirmation.");
                }
                var user = new IdentityUser
                {
                    UserName = model.Email,
                    Email = model.Email
                };
                var result = await _userManager.CreateAsync(user);
                if (result.Succeeded)
                {
                    result = await _userManager.AddLoginAsync(user, info);
                    if (result.Succeeded)
                    {
                        await _signInManager.SignInAsync(user, isPersistent: false);
                        _logger.LogInformation("User created an account using {Name} provider.", info.LoginProvider);
                        return RedirectToLocal(returnUrl);
                    }
                }
                AddErrors(result);
            }

            ViewData["ReturnUrl"] = returnUrl;
            return View(nameof(ExternalLogin), model);
        }

        [HttpGet]
        [AllowAnonymous]
        public async Task<IActionResult> ConfirmEmail(string userId, string code)
        {
            if (userId == null || code == null)
            {
                return RedirectToAction(nameof(HomeController.Index), "Home");
            }
            var user = await _userManager.FindByIdAsync(userId);
            if (user == null)
            {
                throw new ApplicationException($"Unable to load user with ID '{userId}'.");
            }
            var result = await _userManager.ConfirmEmailAsync(user, code);
            return View(result.Succeeded ? "ConfirmEmail" : "Error");
        }

        [HttpGet]
        [AllowAnonymous]
        public IActionResult ForgotPassword()
        {
            return View();
        }

        [HttpPost]
        [AllowAnonymous]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> ForgotPassword(ForgotPasswordViewModel model)
        {
            // Something failed, redisplay form
            if (!ModelState.IsValid)
                return View(model);

            // Check if the user exists in the data store
            var user = await _userManager.FindByEmailAsync(model.Email);

            // If no user is found, or the user has not confirmed their email address yet
            if (user == null || !await _userManager.IsEmailConfirmedAsync(user))
            {
                // Show the confirmation page either way
                return RedirectToAction(nameof(ForgotPasswordConfirmation));
            }

            // For more information on how to enable account confirmation and password reset please 
            // visit https://go.microsoft.com/fwlink/?LinkID=532713
            var code = await _userManager.GeneratePasswordResetTokenAsync(user);
            var callbackUrl = Url.ResetPasswordCallbackLink(user.Id, code, Request.Scheme);

            // Note: This should usually send out the email address but the default implementation for the EmailSender is empty
            await _emailSender.SendEmailAsync(model.Email, "Reset Password", $"Please reset your password by clicking here: <a href='{callbackUrl}'>link</a>");

            // Show the confirmation page
            return RedirectToAction(nameof(ForgotPasswordConfirmation));
        }

        [HttpGet]
        [AllowAnonymous]
        public IActionResult ForgotPasswordConfirmation()
        {
            return View();
        }

        [HttpGet]
        [AllowAnonymous]
        public IActionResult ResetPassword(string code = null)
        {
            if (code == null)
            {
                throw new ApplicationException("A code must be supplied for password reset.");
            }
            var model = new ResetPasswordViewModel
            {
                Code = code
            };
            return View(model);
        }

        [HttpPost]
        [AllowAnonymous]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> ResetPassword(ResetPasswordViewModel model)
        {
            if (!ModelState.IsValid)
            {
                return View(model);
            }
            var user = await _userManager.FindByEmailAsync(model.Email);
            if (user == null)
            {
                // Don't reveal that the user does not exist
                return RedirectToAction(nameof(ResetPasswordConfirmation));
            }
            var result = await _userManager.ResetPasswordAsync(user, model.Code, model.Password);
            if (result.Succeeded)
            {
                return RedirectToAction(nameof(ResetPasswordConfirmation));
            }
            AddErrors(result);
            return View();
        }

        [HttpGet]
        [AllowAnonymous]
        public IActionResult ResetPasswordConfirmation()
        {
            return View();
        }

        [HttpGet]
        public IActionResult AccessDenied()
        {
            return View();
        }

        private void AddErrors(IdentityResult result)
        {
            foreach (var error in result.Errors)
            {
                ModelState.AddModelError(string.Empty, error.Description);
            }
        }

        private IActionResult RedirectToLocal(string returnUrl)
        {
            if (Url.IsLocalUrl(returnUrl))
            {
                return Redirect(returnUrl);
            }
            return RedirectToAction(nameof(HomeController.Index), "Home");
        }
    }
}
