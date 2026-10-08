#region Using
using app_ocr_ai_models.Data;
using app_tramites.Extensions;
using app_tramites.Models.Dto;
using app_tramites.Models.ModelAi;
using app_tramites.Models.ViewModel;
using app_tramites.Services.NexusProcess;
using app_tramites.Utils;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.IO.Compression;
using Azure.Storage.Blobs;

#endregion

namespace SmartAdmin.Web.Controllers
{
    [Authorize]
    public class NexusController(OCRDbContext db, UserManager<IdentityUser> userManager, INexusService nexusService) : Controller
    {

        // GET Nexus/Notes/GetNotes?caseCode=NE-123
        [HttpGet("GetNotes")]
        public async Task<IActionResult> GetNotes(string caseCode)
        {
            if (string.IsNullOrWhiteSpace(caseCode))
                return BadRequest(new { success = false, error = "caseCode requerido" });

            var notes = await db.Note
                .Where(n => n.CaseCode ==Guid.Parse(caseCode))
                .OrderByDescending(n => n.CreatedAt)
                .Select(n => new
                {
                    id = n.NoteId,
                    caseCode = n.CaseCode,
                    title = n.Title,
                    detail = n.Detail,
                    createdAt = n.CreatedAt,
                    createdBy = n.CreatedBy
                })
                .ToListAsync();

            return Ok(notes);
        }

        // DTO para AddNote
        public class AddNoteDto
        {
            public int id { get; set; } // 0 => nuevo, >0 => editar
            public string caseCode { get; set; }
            public string title { get; set; }
            public string detail { get; set; }
        }

        // POST Nexus/Notes/AddNote
        [HttpPost("AddNote")]
        public async Task<IActionResult> AddNote([FromBody] AddNoteDto dto)
        {
            if (dto == null || string.IsNullOrWhiteSpace(dto.caseCode))
                return BadRequest(new { success = false, error = "Payload inválido" });

            dto.title = (dto.title ?? "").Trim();
            dto.detail = (dto.detail ?? "").Trim();

            if (dto.id > 0)
            {
                var existing = await db.Note.FindAsync(dto.id);
                if (existing == null) return NotFound(new { success = false, error = "Nota no encontrada" });

                existing.Title = dto.title;
                existing.Detail = dto.detail;
                // opcional: mantener updatedAt/updatedBy si lo necesitas
                await db.SaveChangesAsync();

                return Ok(new
                {
                    success = true,
                    note = new
                    {
                        id = existing.NoteId,
                        caseCode = existing.CaseCode,
                        title = existing.Title,
                        detail = existing.Detail,
                        createdAt = existing.CreatedAt,
                        createdBy = existing.CreatedBy
                    }
                });
            }
            else
            {
                var note = new Note
                {
                    CaseCode =Guid.Parse(dto.caseCode),
                    Title = dto.title,
                    Detail = dto.detail,
                    CreatedAt = DateTime.Now,
                    CreatedBy = User?.Identity?.Name // opcional, puede ser null
                    
                };

                db.Note.Add(note);
                try
                {
                    await db.SaveChangesAsync();
                }
                catch (Exception ex)
                {

                    throw;
                }

                return Ok(new
                {
                    success = true,
                    note = new
                    {
                        id = note.NoteId,
                        caseCode = note.CaseCode,
                        title = note.Title,
                        detail = note.Detail,
                        createdAt = note.CreatedAt,
                        createdBy = note.CreatedBy
                    }
                });
            }
        }

        // DTO para DeleteNote
        public class DeleteDto
        {
            public int id { get; set; }
        }

        // POST Nexus/Notes/DeleteNote
        [HttpPost("DeleteNote")]
        public async Task<IActionResult> DeleteNote([FromBody] DeleteDto dto)
        {
            if (dto == null || dto.id <= 0) return BadRequest(new { success = false, error = "id inválido" });

            var note = await db.Note.FindAsync(dto.id);
            if (note == null) return NotFound(new { success = false, error = "Nota no encontrada" });

            db.Note.Remove(note);
            await db.SaveChangesAsync();
            return Ok(new { success = true });
        }


        public class SubmitFeedbackDto
        {
            public string CaseCode { get; set; }
            public bool? Helped { get; set; }
            public string Comment { get; set; }
        }

        [HttpPost]
        public async Task<IActionResult> SubmitFeedback([FromBody] SubmitFeedbackDto dto)
        {
            if (dto == null) return BadRequest(new { success = false, message = "Payload inválido" });

            // Validación básica
            if (string.IsNullOrWhiteSpace(dto.CaseCode))
            {
                return BadRequest(new { success = false, message = "caseCode es requerido" });
            }

            try
            {
                var user = await userManager.GetUserAsync(User); // Usuario logeado
                var userName = user?.UserName ?? "Sistema";
                var entity = new CaseReview
                {
                    CaseCode = Guid.Parse(dto.CaseCode),
                    Answer = dto.Helped.Value,
                    ReviewText = string.IsNullOrWhiteSpace(dto.Comment) ? null : dto.Comment,
                    CreatedAt = DateTime.Now,
                    CreatedBy = userName,

                };

                db.CaseReview.Add(entity);
                await db.SaveChangesAsync();

                return Ok(new { success = true, message = "Reseña guardada" });
            }
            catch (DbUpdateException dbEx)
            {
                // Log aquí si tienes logger
                return StatusCode(500, new { success = false, message = "Error guardando en la base de datos" });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { success = false, message = ex.Message });
            }
        }


        public async Task<IActionResult> Details(Guid caseCode)
        {
            var processCase = await db.ProcessCase
                                       .Include(pc => pc.FinalResponseResults).Include(pc => pc.DataFile)
                                       .FirstOrDefaultAsync(pc => pc.CaseCode == caseCode);

            if (processCase == null)
                return NotFound();

            return View(processCase);
        }

        public async Task<IActionResult> Details1(Guid caseCode)
        {

            var user = await userManager.GetUserAsync(User);          
            var processCase = await nexusService.ObtenerDetailsProcessCase(caseCode, user);

            if (processCase == null)
                return NotFound();

            return View(processCase);
        }

        [HttpGet]
        public async Task<IActionResult> ConversationPreview(Guid caseCode)
        {
            if (caseCode == Guid.Empty)
                return BadRequest("caseCode es requerido.");

            var user = await userManager.GetUserAsync(User);
            var details = await nexusService.ObtenerDetailsProcessCase(caseCode, user);

            if (details == null)
                return NotFound();

            return View(details);
        }

        [HttpGet]
        public async Task<IActionResult> GetCaseDocuments(Guid caseCode)
        {
            if (caseCode == Guid.Empty)
                return BadRequest(new { success = false, message = "caseCode es requerido." });

            var processCase = await nexusService.ObtenerProcessCase(caseCode);
            if (processCase == null)
                return NotFound(new { success = false, message = "Caso no encontrado." });

            var items = processCase.DataFile
                .OrderByDescending(x => x.CreatedDate)
                .Select(MapDataFile)
                .ToList();

            return Json(items);
        }

        [HttpGet]
        public async Task<IActionResult> GetCaseDocumentPreview(Guid caseCode, int fileId)
        {
            if (caseCode == Guid.Empty || fileId <= 0)
                return BadRequest(new { success = false, message = "caseCode y fileId son requeridos." });

            var processCase = await nexusService.ObtenerProcessCase(caseCode);
            if (processCase == null)
                return NotFound(new { success = false, message = "Caso no encontrado." });

            var file = processCase.DataFile.FirstOrDefault(x => x.Id == fileId);
            if (file == null)
                return NotFound(new { success = false, message = "Documento no encontrado." });

            var originalName = !string.IsNullOrWhiteSpace(file.OriginalName)
                ? file.OriginalName
                : file.FileUri;
            var extension = Path.GetExtension(originalName)?.ToLowerInvariant() ?? string.Empty;
            var artifact = await nexusService.ObtenerArtefactoDocumentoAsync(file.FileUri);

            return Json(new
            {
                id = file.Id,
                text = file.Text ?? string.Empty,
                originalName,
                extension,
                type = GetDocumentType(extension),
                artifactAvailable = artifact != null,
                artifactUrl = Url.Action(nameof(GetCaseDocumentArtifact), "Nexus", new { caseCode, fileId }),
                insightSummary = artifact?.Summary
            });
        }

        [HttpGet]
        public async Task<IActionResult> GetCaseDocumentArtifact(Guid caseCode, int fileId)
        {
            if (caseCode == Guid.Empty || fileId <= 0)
                return BadRequest(new { success = false, message = "caseCode y fileId son requeridos." });

            var processCase = await nexusService.ObtenerProcessCase(caseCode);
            if (processCase == null)
                return NotFound(new { success = false, message = "Caso no encontrado." });

            var file = processCase.DataFile.FirstOrDefault(x => x.Id == fileId);
            if (file == null)
                return NotFound(new { success = false, message = "Documento no encontrado." });

            var artifact = await nexusService.ObtenerArtefactoDocumentoAsync(file.FileUri);
            if (artifact == null)
                return NotFound(new { success = false, message = "No existe artefacto OCR para este documento." });

            return Json(artifact);
        }

        [HttpGet]
        public async Task<IActionResult> DownloadCaseDocument(Guid caseCode, int fileId, bool inline = false)
        {
            if (caseCode == Guid.Empty || fileId <= 0)
                return BadRequest(new { success = false, message = "caseCode y fileId son requeridos." });

            // Un documento de un caso de Auditoría de otro auditor no se sirve (los demás
            // procesos no se reparten por dueño).
            var acceso = HttpContext.RequestServices.GetService(typeof(app_ocr_ai_models.Services.Seguridad.AccesoCasos))
                         as app_ocr_ai_models.Services.Seguridad.AccesoCasos;
            if (acceso != null && !acceso.VeTodos(User)
                && await db.ProcessCase.AnyAsync(c => c.CaseCode == caseCode && c.DefinitionCode == "AUDITORIA_MEDICINA"))
            {
                var dueno = await app_ocr_ai_models.Services.Seguridad.AccesoCasos.DuenoAsync(db, caseCode);
                if (!acceso.EsSuyo(User, dueno))
                    return StatusCode(403, "Este documento es de un caso de otro auditor.");
            }

            // Solo el documento pedido, y solo si es de ESE caso. Antes se cargaba el caso entero
            // (todos sus documentos con su texto OCR) por cada documento que se abría.
            var file = await db.DataFile.AsNoTracking()
                .Where(x => x.Id == fileId && x.CaseCode == caseCode)
                .Select(x => new DataFile { Id = x.Id, CaseCode = x.CaseCode, FileUri = x.FileUri, OriginalName = x.OriginalName, Text = "" })
                .FirstOrDefaultAsync();
            if (file == null)
                return NotFound(new { success = false, message = "Documento no encontrado." });

            if (string.IsNullOrWhiteSpace(file.FileUri))
                return BadRequest(new { success = false, message = "El documento no tiene una ubicación válida." });

            var blobCfg = await db.AzureBlobConf.AsNoTracking().FirstOrDefaultAsync();

            // Visor: el blob se entrega EN FLUJO y con rangos (Accept-Ranges). PDF.js pide solo los
            // trozos que necesita y pinta la primera hoja sin esperar el archivo entero (antes el
            // servidor bajaba los 9,8 MB completos antes del primer byte: 3,8 s). Queda en la caché
            // del navegador: reabrirlo es inmediato.
            if (inline)
            {
                var blobInline = TryCreateBlobClient(file.FileUri, blobCfg);
                if (blobInline != null)
                {
                    try
                    {
                        var props = await blobInline.GetPropertiesAsync();
                        var nombreInline = !string.IsNullOrWhiteSpace(file.OriginalName) ? file.OriginalName : Path.GetFileName(file.FileUri);
                        var tipoInline = props.Value.ContentType;
                        if (string.IsNullOrWhiteSpace(tipoInline) || tipoInline.StartsWith("application/octet-stream", StringComparison.OrdinalIgnoreCase))
                            tipoInline = GetContentTypeForExtension(Path.GetExtension(nombreInline)?.ToLowerInvariant() ?? string.Empty);
                        var flujo = await blobInline.OpenReadAsync(new Azure.Storage.Blobs.Models.BlobOpenReadOptions(allowModifications: false) { BufferSize = 1024 * 1024 });
                        var cd = new Microsoft.Net.Http.Headers.ContentDispositionHeaderValue("inline");
                        cd.SetHttpFileName(nombreInline);
                        Response.Headers["Content-Disposition"] = cd.ToString();
                        Response.Headers["Cache-Control"] = "private, max-age=3600";
                        return File(flujo, tipoInline, enableRangeProcessing: true);
                    }
                    catch (Azure.RequestFailedException)
                    {
                        // sigue por la vía de siempre (descarga completa + respaldo HTTP)
                    }
                }
            }

            var download = await DownloadStoredDocumentAsync(file, blobCfg);
            if (download.Bytes == null)
                return BadRequest(new { success = false, message = $"No se pudo descargar el documento. {download.Error}" });

            var originalName = !string.IsNullOrWhiteSpace(file.OriginalName)
                ? file.OriginalName
                : Path.GetFileName(file.FileUri);
            var extension = Path.GetExtension(originalName)?.ToLowerInvariant() ?? string.Empty;
            var contentType = download.ContentType;

            // El Blob de M-Files/Azure suele venir como "application/octet-stream": con
            // ese MIME el navegador NO puede renderizar el PDF en un <iframe> (marco en
            // blanco + descarga forzada). Cuando la extensión nos dice qué es, manda la
            // extensión sobre el genérico del storage.
            var porExtension = GetContentTypeForExtension(extension);
            if (string.IsNullOrWhiteSpace(contentType)
                || contentType.StartsWith("application/octet-stream", StringComparison.OrdinalIgnoreCase))
            {
                contentType = porExtension;
            }

            if (inline)
            {
                // Visor embebido: 'inline' + nombre para que el visor nativo del navegador
                // lo abra en el marco en vez de descargarlo.
                Response.Headers["Content-Disposition"] =
                    new System.Net.Mime.ContentDisposition
                    {
                        Inline = true,
                        FileName = originalName
                    }.ToString();
                return File(download.Bytes, contentType);
            }

            return File(download.Bytes, contentType, originalName);
        }

        [HttpGet]
        public async Task<IActionResult> DownloadCaseDocumentsZip(Guid caseCode)
        {
            try
            {
                if (caseCode == Guid.Empty)
                    return BadRequest(new { success = false, message = "caseCode es requerido." });

                var processCase = await nexusService.ObtenerProcessCase(caseCode);
                if (processCase == null)
                    return NotFound(new { success = false, message = "Caso no encontrado." });

                var files = processCase.DataFile
                    .Where(x => !string.IsNullOrWhiteSpace(x.FileUri))
                    .OrderBy(x => x.CreatedDate)
                    .ToList();

                if (files.Count == 0)
                    return BadRequest(new { success = false, message = "El caso no tiene documentos para descargar." });

                var blobCfg = await db.AzureBlobConf.AsNoTracking().FirstOrDefaultAsync();
                using var zipStream = new MemoryStream();
                using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create, leaveOpen: true))
                using (var httpClient = new HttpClient())
                {
                    var usedEntryNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var errors = new List<string>();
                    var addedFiles = 0;

                    foreach (var file in files)
                    {
                        var entryName = GetUniqueZipEntryName(ResolveDocumentDownloadName(file), usedEntryNames);

                        try
                        {
                            var download = await DownloadStoredDocumentAsync(file, blobCfg, httpClient);
                            if (download.Bytes == null)
                            {
                                errors.Add($"{entryName}: {download.Error}");
                                continue;
                            }

                            var entry = archive.CreateEntry(entryName, CompressionLevel.Fastest);
                            await using var entryStream = entry.Open();
                            await entryStream.WriteAsync(download.Bytes, 0, download.Bytes.Length);
                            addedFiles++;
                        }
                        catch (Exception ex)
                        {
                            errors.Add($"{entryName}: {ex.Message}");
                        }
                    }

                    if (errors.Count > 0)
                    {
                        var errorEntry = archive.CreateEntry("errores-descarga.txt", CompressionLevel.Fastest);
                        await using var errorStream = new StreamWriter(errorEntry.Open());
                        await errorStream.WriteLineAsync("Algunos documentos no pudieron agregarse al ZIP:");
                        await errorStream.WriteLineAsync();
                        foreach (var error in errors)
                        {
                            await errorStream.WriteLineAsync($"- {error}");
                        }
                    }

                    if (addedFiles == 0)
                        return BadRequest(new { success = false, message = "No fue posible descargar los documentos del caso." });
                }

                var zipBytes = zipStream.ToArray();
                var shortCaseCode = processCase.CaseCode.ToString().Split('-').FirstOrDefault() ?? processCase.CaseCode.ToString();
                return File(zipBytes, "application/zip", $"NE-{shortCaseCode}-documentos.zip");
            }
            catch (Exception ex)
            {
                return StatusCode(StatusCodes.Status500InternalServerError, new
                {
                    success = false,
                    message = string.IsNullOrWhiteSpace(ex.Message)
                        ? "No se pudo generar el ZIP del caso."
                        : ex.Message
                });
            }
        }

        public async Task<IActionResult> Index(
            int page = 1,
            int pageSize = 10,
            int windowDays = 0,
            string? search = null,
            string? status = null,
            string? type = null,
            string? process = null,
            string? period = null)
        {
            var vm = new QueryInput { ProcessCode = "" };
            // Validar que el usuario esté autenticado
            var user = await userManager.GetUserAsync(User);
            if (user == null)
            {
                return Unauthorized(new { success = false, message = "Usuario no autenticado." });
            }

            // Obtener los roles del usuario
            var roles = await userManager.GetRolesAsync(user);

            if (roles == null || roles.Count == 0)
            {
                return Unauthorized(new { success = false, message = "Usuario sin accesos." });
            }
            var casePage = await nexusService.ObtenerProcesos(
                user,
                roles,
                page,
                pageSize,
                windowDays,
                search,
                status,
                type,
                process,
                period);
            ViewBag.ProcessCasePage = casePage;
            return View(vm);
        }


        // POST: /Nexus/ProcessPending
        [HttpPost]
        public async Task<IActionResult> ProcessCaseAjax([FromForm] Guid caseCode, [FromForm] string? processCode = null)
        {
            try
            {
                PromptRequest req = new()
                {
                    CaseCode = caseCode,
                    Message = string.Empty,
                    FileUrls = [],
                    Origin = ConstanteTipoAgente.Principal,
                    ProcessCode = processCode ?? string.Empty
                };

                //var final = await EjecutarFinalResponse(caseCode);
                var final = await nexusService.EjecutarPrompt(req);
                var txt = string.Join(" ", final.ResponseText.ToLower());

                // Detectar tipo de caso
                string resumenCategoria;
                if (txt.Contains("**hospital del día**"))
                    resumenCategoria = "Hospital del Día";
                else if (txt.Contains("**hospitalario**"))
                    resumenCategoria = "Hospitalario";
                else if (txt.Contains("**ambulatorio**"))
                    resumenCategoria = "Ambulatorio";
                else
                    resumenCategoria = "No Definido";

                return Json(new
                {
                    caseCode,
                    typeCase = resumenCategoria,
                    processCode = req.ProcessCode
                });
            }
            catch (NegocioException ex)
            {
                return BadRequest(new { success = false, message = ex.Message });
            }
            catch (Exception ex)
            {
                return StatusCode(StatusCodes.Status500InternalServerError, new
                {
                    success = false,
                    message = string.IsNullOrWhiteSpace(ex.Message)
                        ? "No se pudo procesar el caso."
                        : ex.Message
                });
            }
        }

        // 3. ProcessPending: procesa todos los casos pendientes uno a uno
        //[HttpPost]
        //public async Task<IActionResult> ProcessPending()
        //{
        //    var pendientes = await db.ProcessCase
        //        .Include(pc => pc.FinalResponseResults)
        //        .Where(pc => !pc.FinalResponseResults.Any())
        //        .ToListAsync();

        //    foreach (var pc in pendientes)
        //    {
        //        await EjecutarFinalResponse(pc.CaseCode);
        //    }

        //    return Json(new { processed = pendientes.Count });
        //}        


        public class OutputHistory
        {
            public string OriginalText { get; set; } = string.Empty;
            public List<string> GeneratedSteps { get; set; } = new();
        }

        //public class ChatRequest
        //{
        //    public Guid CaseCode { get; set; }
        //    public string Message { get; set; } = "";
        //    public List<string> FileUrls { get; set; } = new();
        //    public string Origin { get; set; }
        //}

        // Models/ChatRequest.cs
        //public class ChatRequest
        //{
        //    public Guid CaseCode { get; set; }
        //    public string Message { get; set; } = "";
        //    public List<string> FileUrls { get; set; } = new();
        //}

        // Controllers/NexusController.cs
        //[HttpPost]
        //public async Task<IActionResult> ChatAjax([FromBody] ChatRequest req)
        //{
        //    if (req == null
        //        || req.CaseCode == Guid.Empty
        //        )
        //        return BadRequest("Datos inválidos.");

        //    // 1) Recupera el caso y sus archivos
        //    var processCase = await db.ProcessCase
        //        .Include(pc => pc.DataFile)
        //        .FirstOrDefaultAsync(pc => pc.CaseCode == req.CaseCode);
        //    if (processCase == null)
        //        return NotFound("Caso no encontrado.");

        //    var usuario = await userManager.GetUserAsync(User);

        //    // 2) Lógica para elegir prompt / agent según req.Origin
        //    //    Si Origin está vacío -> usar el prompt / agente por defecto ("chat-nexus")
        //    OPAIPrompt prompt = null;
        //    Agent agent = null;
        //    FinalResponseConfig config = null;
        //    OPAIModelPrompt promtModel = null;

        //    if (string.IsNullOrWhiteSpace(req.Origin))
        //    {
        //        // comportamiento actual por defecto
        //        // Updated line to handle possible null value by using the null-coalescing operator
        //        config = db.FinalResponseConfig.FirstOrDefault(x => x.ProcessCode == "A-HOSP" && x.IsEnabled)
        //                 ?? throw new InvalidOperationException("FinalResponseConfig not found for ProcessCode 'A-HOSP'.");
        //        // Updated line to handle possible null value by using the null-coalescing operator
        //        prompt = await db.OPAIPrompt.FirstOrDefaultAsync(x => x.Code == "chat-nexus")
        //                 ?? throw new InvalidOperationException("Prompt with code 'chat-nexus' not found.");

        //        // Updated the line to handle possible null value by using the null-coalescing operator
        //        config = db.FinalResponseConfig.FirstOrDefault(x => x.ProcessCode == "A-HOSP" && x.IsEnabled)
        //                 ?? throw new InvalidOperationException("FinalResponseConfig not found for ProcessCode 'A-HOSP'.");
        //        // Updated line to handle possible null value by using the null-coalescing operator
        //        agent = await db.Agent.Include(a => a.AgentConfig).FirstOrDefaultAsync(x => x.Code == config.AgentCode)
        //                ?? throw new InvalidOperationException($"Agent not found for AgentCode '{config.AgentCode}'.");

        //    }
        //    else
        //    {
        //        // Intentar localizar un prompt con el código enviado en Origin
        //        prompt = await db.OPAIPrompt.FirstOrDefaultAsync(x => x.Code == req.Origin);

        //        if (prompt != null)
        //        {
        //            // Encontramos un prompt específico: usamos su contenido
        //            // (aún usamos el config/agent por defecto salvo que tengas mapping adicional)
        //            config = db.FinalResponseConfig.FirstOrDefault(x => x.ProcessCode == "A-HOSP" && x.IsEnabled);
        //            promtModel = db.OPAIModelPrompt.FirstOrDefault(x => x.PromptCode ==prompt.Code);
        //            agent = await db.Agent.Include(a => a.AgentConfig).FirstOrDefaultAsync(x => x.Code == promtModel.ModelCode);
        //        }
        //        else
        //        {
        //            // Si no hay prompt, intentar buscar un Agent con ese código
        //            agent = await db.Agent.Include(a => a.AgentConfig).FirstOrDefaultAsync(x => x.Code == req.Origin);
        //            if (agent != null)
        //            {
        //                // Si existe un Agent con ese código, intentar obtener la FinalResponseConfig relacionado
        //                config = db.FinalResponseConfig.FirstOrDefault(x => x.AgentCode == agent.Code && x.IsEnabled)
        //                         ?? db.FinalResponseConfig.FirstOrDefault(x => x.ProcessCode == "A-HOSP" && x.IsEnabled);
        //            }
        //            else
        //            {
        //                // Fallback: usamos el prompt/agent por defecto
        //                prompt = await db.OPAIPrompt.FirstOrDefaultAsync(x => x.Code == "chat-nexus");
        //                config = db.FinalResponseConfig.FirstOrDefault(x => x.ProcessCode == "A-HOSP" && x.IsEnabled);
        //                agent = await db.Agent.Include(a => a.AgentConfig).FirstOrDefaultAsync(x => x.Code == config.AgentCode);
        //            }
        //        }
        //    }

        //    // 3) Construir prompts para la llamada a OpenAI
        //    string systemPrompt = prompt?.Content ?? "Sistema por defecto ... (revisa configuraciones)";
        //    var userContent = req.Message;

        //    // Adjuntamos el texto de los DataFile del caso
        //    var combined = new StringBuilder();

        //    foreach (var df in processCase.DataFile)
        //    {
        //        var fileName = System.IO.Path.GetFileName(df.FileUri);
        //        var ext = System.IO.Path.GetExtension(df.FileUri)?.ToLower().TrimStart('.') ?? "";
        //        combined.AppendLine($"documento: {fileName}.{ext}---{df.Text}---");
        //    }

        //    var allText = combined.ToString();

        //    // Si el cliente envió file URLs explícitas, podemos anexarlas o hacer algo con ellas:
        //    if (req.FileUrls != null && req.FileUrls.Any())
        //    {
        //        userContent += "\n\nArchivos remitidos por el cliente:\n" + string.Join("\n", req.FileUrls);
        //    }

        //    userContent += $"\n\nInformación del Caso número NE-{(processCase.CaseCode.ToString()?.Split('-').FirstOrDefault() ?? "")}: Usuario que consulta: Auditor de Saldusa\n"
        //                   + allText;

        //    var metadata = !string.IsNullOrWhiteSpace(config.MetadataJson)
        //        ? JsonSerializer.Deserialize<FinalResponseMetadata>(config.MetadataJson)!
        //        : new FinalResponseMetadata();


        //    var aiDto = await nexusService.CallOpenAiAsync(
        //        agent: agent,
        //        systemContent: systemPrompt,
        //        userText: userContent,
        //        dataFileId: processCase.DataFile.First().Id,
        //        stepOrder: 0,
        //        maxTokens: metadata.MaxTokens ?? 16000,
        //        temperature: 0.2,
        //        topP: 1.0
        //    );

        //    // 5) Guardar resultado en BD (igual que antes)
        //    var final = new FinalResponseResult
        //    {
        //        CaseCode = req.CaseCode,
        //        ResponseText = aiDto.ResultText,
        //        CreatedDate = DateTime.Now
        //    };
        //    db.FinalResponseResult.Add(final);
        //    await db.SaveChangesAsync();

        //    // 6) Devolver la respuesta
        //    return Json(new
        //    {
        //        response = aiDto.ResultText,
        //        timestamp = final.CreatedDate.ToLocalTime().ToString("dd/MM/yyyy HH:mm")
        //    });
        //}




        [HttpPost]
        public async Task<IActionResult> CreateCaseProcess([FromBody] QueryInput input)
        {
            try
            {
                var respuesta = await nexusService.CreateCaseProcess(input);
                return Ok(respuesta);                
            }
            catch(NegocioException e)
            {
                return NotFound(new
                {
                    error = true,
                    message = e.Message,
                    errorCode = e.ErrorCode
                });
            }
            catch (Exception ex)
            {
                return BadRequest(new
                {
                    error = true,
                    message = ex.Message,
                });
            }
        }

        [HttpPost]
        public async Task<IActionResult> AddCaseDocuments([FromBody] CaseDocumentsRequest request)
        {
            try
            {
                if (request == null)
                    return BadRequest(new { error = true, message = "Payload inválido." });

                var files = await nexusService.AddDocumentsToCase(request.CaseCode, request.Files);
                var items = files
                    .OrderByDescending(x => x.CreatedDate)
                    .Select(MapDataFile)
                    .ToList();

                return Ok(new
                {
                    success = true,
                    items
                });
            }
            catch (NegocioException e)
            {
                return NotFound(new
                {
                    error = true,
                    message = e.Message,
                    errorCode = e.ErrorCode
                });
            }
            catch (Exception ex)
            {
                return BadRequest(new
                {
                    error = true,
                    message = ex.Message
                });
            }
        }

        //private async Task<OpenAiResponseDto> CallOpenAiAsync(
        //    Agent agent,
        //    string systemContent,
        //    string userText,
        //    int dataFileId,
        //    int stepOrder,
        //    int maxTokens = 1000,
        //    double temperature = 0.2,
        //    double topP = 1.0)
        //{
        //    var messages = new[]
        //    {
        //        new { role = "system", content = systemContent },
        //        new { role = "user",   content = userText     }
        //    };

        //    var requestBody = new
        //    {
        //        messages,
        //        max_tokens = maxTokens,
        //        temperature,
        //        top_p = topP
        //    };

        //    var requestJson = JsonSerializer.Serialize(requestBody);
        //    var startedAt = DateTime.Now;

        //    using var httpClient = new HttpClient();
        //    httpClient.DefaultRequestHeaders.Add("api-key", agent.AgentConfig.ApiKey);
        //    var response = await httpClient.PostAsync(
        //        agent.AgentConfig.EndpointUrl,
        //        new StringContent(requestJson, Encoding.UTF8, "application/json"));

        //    var resultJson = await response.Content.ReadAsStringAsync();
        //    var ai = JsonSerializer.Deserialize<ResultOpenAi>(resultJson);
        //    var rawText = ai?.choices?.FirstOrDefault()?.message?.content ?? "";
        //    var matchResult = Regex.Match(rawText, @"```(?:\w*\n)?(.*?)```", RegexOptions.Singleline);
        //    var cleaned = matchResult.Success
        //        ? matchResult.Groups[1].Value.Trim()
        //        : rawText.Trim();

        //    var finishedAt = DateTime.Now;

        //    return new OpenAiResponseDto
        //    {
        //        DataFileId = dataFileId,
        //        StepOrder = stepOrder,
        //        RequestJson = requestJson,
        //        ResultText = cleaned,
        //        PromptTokens = ai?.usage?.prompt_tokens ?? 0,
        //        CompletionTokens = ai?.usage?.completion_tokens ?? 0,
        //        StartedAt = startedAt,
        //        FinishedAt = finishedAt
        //    };
        //}

        //private async Task<(string Url, string Text)> ProcessFileAsync(
        // OcrFile file,
        // OCRSetting ocrSetting,
        // AzureBlobConf blobCfg,
        // int timeoutMilliseconds = 90000) // 30 segundos por defecto
        //{
        //    using var cts = new CancellationTokenSource(timeoutMilliseconds);

        //    try
        //    {
        //        // Subir blob
        //        var blobUrl = await UploadBlobAsync(file, blobCfg);

        //        // Ejecutar OCR con timeout
        //        var clientOcr = new DocumentIntelligenceClient(
        //            new Uri(ocrSetting.Endpoint),
        //            new AzureKeyCredential(ocrSetting.ApiKey));

        //        var operation = await clientOcr.AnalyzeDocumentAsync(
        //            WaitUntil.Completed,
        //            ocrSetting.ModelId,
        //            new Uri(blobUrl),
        //            cancellationToken: cts.Token);

        //        return (Url: blobUrl, Text: operation.Value.Content);
        //    }
        //    catch (TaskCanceledException ex)
        //    {
        //        throw new TimeoutException($"El procesamiento del archivo superó el tiempo límite de {timeoutMilliseconds} ms.");
        //    }
        //}


        //private async Task<string> UploadBlobAsync(
        //    OcrFile file,
        //    AzureBlobConf blobCfg)
        //{
        //    var blobServiceClient = new BlobServiceClient(blobCfg.ConnectionString);
        //    var containerClient = blobServiceClient.GetBlobContainerClient(blobCfg.ContainerName);
        //    await containerClient.CreateIfNotExistsAsync();

        //    var blobName = $"{Guid.NewGuid()}{file.Extension}";
        //    var blobClient = containerClient.GetBlobClient(blobName);

        //    await using var ms = new MemoryStream(Convert.FromBase64String(file.Content));
        //    await blobClient.UploadAsync(ms, overwrite: true);

        //    return blobClient.Uri.ToString();
        //}

        //public Stream Base64ToStream(string base64String)
        //{
        //    byte[] bytes = Convert.FromBase64String(base64String);
        //    return new MemoryStream(bytes);
        //}
        //public async Task<string> UploadFileAsync(Stream fileStream, string extension)
        //{
        //    var config = await db.AzureBlobConf
        //        .FirstOrDefaultAsync();

        //    var blobServiceClient = new BlobServiceClient(config.ConnectionString);
        //    var containerClient = blobServiceClient.GetBlobContainerClient(config.ContainerName);

        //    await containerClient.CreateIfNotExistsAsync();

        //    var name = $"{Guid.NewGuid()}{extension}";
        //    var blobClient = containerClient.GetBlobClient(name);
        //    await blobClient.UploadAsync(fileStream, overwrite: true);

        //    return blobClient.Uri.ToString();
        //}

        [HttpGet]
        public async Task<IActionResult> GetProcessesByUser()
        {

            // Validar que el usuario esté autenticado
            var user = await userManager.GetUserAsync(User);
            if (user == null)
            {
                return Unauthorized(new { success = false, message = "Usuario no autenticado." });
            }

            // Obtener los roles del usuario
            var roles = await userManager.GetRolesAsync(user);

            if (roles == null || roles.Count == 0)
            {
                return Unauthorized(new { success = false, message = "Usuario sin accesos." });
            }

            var respuesta = await nexusService.GetProcessesByUser(user, roles);            

            // Devolver los procesos como JSON
            return Json(respuesta);

        }        

        [HttpPost]
        public async Task<IActionResult> EjecutarPrompt([FromBody] PromptRequest req)
        {
            var user = await userManager.GetUserAsync(User);
            if (req == null || req.CaseCode == Guid.Empty || string.IsNullOrEmpty(req.Origin))
                return BadRequest("Datos inválidos.");

            req.Usuario = user?.UserName ?? "Sistema";
            var respuesta =  await nexusService.EjecutarPrompt(req);

            if (respuesta == null)
            {
                return NotFound("No se puede ejecutar la acción con los datos proporcionados.");
            }

            return Json(new
            {
                response = respuesta.ResponseText,
                timestamp = respuesta.CreatedDate.ToLocalTime().ToString("dd/MM/yyyy HH:mm"),
                request = respuesta.RequestText
            });
        }

        private static object MapDataFile(DataFile file)
        {
            var originalName = !string.IsNullOrWhiteSpace(file.OriginalName)
                ? file.OriginalName
                : file.FileUri;
            var extension = Path.GetExtension(originalName)?.ToLowerInvariant() ?? string.Empty;
            var type = GetDocumentType(extension);

            return new
            {
                id = file.Id,
                url = file.FileUri,
                originalName,
                extension,
                type,
                createdDate = file.CreatedDate
            };
        }

        private static string GetDocumentType(string extension)
        {
            return extension.ToLowerInvariant() switch
            {
                ".pdf" => "pdf",
                ".jpg" or ".jpeg" or ".png" or ".webp" or ".bmp" or ".tif" or ".tiff" => "img",
                ".xml" or ".html" or ".htm" => "markup",
                _ => "other"
            };
        }

        private static string GetContentTypeForExtension(string extension)
        {
            return extension.ToLowerInvariant() switch
            {
                ".pdf" => "application/pdf",
                ".jpg" or ".jpeg" => "image/jpeg",
                ".png" => "image/png",
                ".webp" => "image/webp",
                ".bmp" => "image/bmp",
                ".tif" or ".tiff" => "image/tiff",
                ".xml" => "application/xml",
                ".html" or ".htm" => "text/html; charset=utf-8",
                ".txt" => "text/plain; charset=utf-8",
                _ => "application/octet-stream"
            };
        }

        private static string ResolveDocumentDownloadName(DataFile file)
        {
            var candidate = !string.IsNullOrWhiteSpace(file.OriginalName)
                ? file.OriginalName
                : Path.GetFileName(file.FileUri);

            candidate = Path.GetFileName(candidate);
            if (string.IsNullOrWhiteSpace(candidate))
                candidate = $"documento-{file.Id}";

            foreach (var invalidChar in Path.GetInvalidFileNameChars())
            {
                candidate = candidate.Replace(invalidChar, '_');
            }

            return candidate;
        }

        private async Task<(byte[]? Bytes, string? ContentType, string? Error)> DownloadStoredDocumentAsync(
            DataFile file,
            AzureBlobConf? blobCfg,
            HttpClient? httpClient = null)
        {
            if (string.IsNullOrWhiteSpace(file.FileUri))
                return (null, null, "El documento no tiene una ubicación válida.");

            string? blobError = null;
            var blobClient = TryCreateBlobClient(file.FileUri, blobCfg);
            if (blobClient != null)
            {
                try
                {
                    var blobDownload = await blobClient.DownloadContentAsync();
                    return (blobDownload.Value.Content.ToArray(), blobDownload.Value.Details.ContentType, null);
                }
                catch (Exception ex)
                {
                    blobError = ex.Message;
                }
            }

            var ownsHttpClient = httpClient == null;
            httpClient ??= new HttpClient();

            try
            {
                using var response = await httpClient.GetAsync(file.FileUri, HttpCompletionOption.ResponseHeadersRead);
                if (!response.IsSuccessStatusCode)
                {
                    var httpError = $"No se pudo descargar el archivo remoto ({(int)response.StatusCode}).";
                    var composedError = string.IsNullOrWhiteSpace(blobError)
                        ? httpError
                        : $"Blob: {blobError}. HTTP: {httpError}";
                    return (null, null, composedError);
                }

                var bytes = await response.Content.ReadAsByteArrayAsync();
                return (bytes, response.Content.Headers.ContentType?.ToString(), null);
            }
            catch (Exception ex)
            {
                var composedError = string.IsNullOrWhiteSpace(blobError)
                    ? ex.Message
                    : $"Blob: {blobError}. HTTP: {ex.Message}";
                return (null, null, composedError);
            }
            finally
            {
                if (ownsHttpClient)
                    httpClient.Dispose();
            }
        }

        private static BlobClient? TryCreateBlobClient(string fileUrl, AzureBlobConf? blobCfg)
        {
            if (blobCfg == null ||
                string.IsNullOrWhiteSpace(blobCfg.ConnectionString) ||
                string.IsNullOrWhiteSpace(fileUrl) ||
                !Uri.TryCreate(fileUrl, UriKind.Absolute, out var uri))
            {
                return null;
            }

            var path = uri.AbsolutePath.Trim('/');
            if (string.IsNullOrWhiteSpace(path))
                return null;

            var separatorIndex = path.IndexOf('/');
            if (separatorIndex <= 0 || separatorIndex >= path.Length - 1)
                return null;

            var containerName = path[..separatorIndex];
            if (!string.IsNullOrWhiteSpace(blobCfg.ContainerName) &&
                !containerName.Equals(blobCfg.ContainerName, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var blobName = Uri.UnescapeDataString(path[(separatorIndex + 1)..]);
            if (string.IsNullOrWhiteSpace(blobName))
                return null;

            var blobServiceClient = new BlobServiceClient(blobCfg.ConnectionString);
            return blobServiceClient
                .GetBlobContainerClient(containerName)
                .GetBlobClient(blobName);
        }

        private static string GetUniqueZipEntryName(string fileName, HashSet<string> usedEntryNames)
        {
            if (usedEntryNames.Add(fileName))
                return fileName;

            var baseName = Path.GetFileNameWithoutExtension(fileName);
            var extension = Path.GetExtension(fileName);
            var suffix = 2;
            string candidate;

            do
            {
                candidate = $"{baseName} ({suffix}){extension}";
                suffix++;
            }
            while (!usedEntryNames.Add(candidate));

            return candidate;
        }
    }
}

