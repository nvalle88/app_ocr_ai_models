#region Using

using System.ComponentModel.DataAnnotations;

#endregion

namespace app_ocr_ai_models.Models.AccountViewModels
{
    public class LoginViewModel
    {
        // Correo o usuario de red de Salud: con el ingreso de Salud encendido se escribe el usuario.
        [Required]
        public string Email { get; set; }

        [Required]
        [DataType(DataType.Password)]
        public string Password { get; set; }

        [Display(Name = "Remember me?")]
        public bool RememberMe { get; set; }
    }
}
