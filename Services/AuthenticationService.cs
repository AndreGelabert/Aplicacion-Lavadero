using FirebaseAdmin.Auth;
using Newtonsoft.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Google.Cloud.Firestore;
using Firebase.Models;
using static Firebase.Models.AuthModels;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Firebase.Tests")]

namespace Firebase.Services
{
    /// <summary>
    /// Servicio para manejar operaciones de autenticación con Firebase.
    /// Proporciona métodos para login, registro y autenticación con Google.
    /// </summary>
    public class AuthenticationService
    {
        #region Dependencias
        private readonly IConfiguration _configuration;
        private readonly FirestoreDb _firestore;
        private readonly IAuditWriter _auditService;
        private readonly HttpClient _httpClient;
        private readonly string _firebaseApiKey;
        private readonly Func<string, Task<(string Uid, string Email, string Name)>> _verifyGoogleToken;
        internal Func<Task>? BeforeGoogleProvisioningTransaction { get; set; }

        /// <summary>
        /// Constructor del servicio de autenticación.
        /// </summary>
        /// <param name="configuration">Configuración de la aplicación.</param>
        /// <param name="firestore">Instancia de FirestoreDb.</param>
        /// <param name="auditService">Servicio de auditoría.</param>
        /// <param name="httpClient">Cliente HTTP para llamadas a Firebase.</param>
        public AuthenticationService(IConfiguration configuration, FirestoreDb firestore, IAuditWriter auditService, HttpClient httpClient)
            : this(configuration, firestore, auditService, httpClient, VerifyGoogleTokenAsync)
        {
        }

        internal AuthenticationService(IConfiguration configuration, FirestoreDb firestore, IAuditWriter auditService, HttpClient httpClient,
            Func<string, Task<(string Uid, string Email, string Name)>> verifyGoogleToken)
        {
            _verifyGoogleToken = verifyGoogleToken ?? throw new ArgumentNullException(nameof(verifyGoogleToken));
            _configuration = configuration;
            _firestore = firestore;
            _auditService = auditService;
            _httpClient = httpClient;
            _firebaseApiKey = _configuration["LocalEmulators:Enabled"] == "true"
                ? "local-emulator"
                : _configuration["Firebase:ApiKey"] ?? throw new InvalidOperationException("Firebase API Key no configurada");

            // Aumentar timeout para navegadores con bloqueo de trackers (Brave, Firefox con privacidad estricta)
            _httpClient.Timeout = TimeSpan.FromSeconds(30);
        }
        #endregion

        #region Autenticación con Email

        /// <summary>
        /// Autentica un usuario con email y contraseña usando Firebase.
        /// </summary>
        /// <param name="email">Email del usuario.</param>
        /// <param name="password">Contraseña del usuario.</param>
        /// <returns>Resultado de la operación de autenticación.</returns>
        public async Task<AuthenticationResult> AuthenticateWithEmailAsync(string email, string password)
        {
            try
            {
                var loginInfo = new
                {
                    email = email,
                    password = password,
                    returnSecureToken = true
                };

                var content = new StringContent(JsonConvert.SerializeObject(loginInfo), Encoding.UTF8, "application/json");
                var uri = Firebase.Security.LocalEmulatorSettings.IdentityToolkitUrl(_configuration["LocalEmulators:Enabled"] == "true", "signInWithPassword", _firebaseApiKey);
                var response = await _httpClient.PostAsync(uri, content);

                if (!response.IsSuccessStatusCode)
                {
                    var errorResponse = await response.Content.ReadAsStringAsync();
                    var firebaseError = JsonConvert.DeserializeObject<FirebaseErrorResponse>(errorResponse);
                    var errorCode = firebaseError?.error?.message?.Split(' ').FirstOrDefault() ?? "UNKNOWN_ERROR";

                    return AuthenticationResult.Failure(GetFirebaseErrorMessage(errorCode));
                }

                var responseData = await response.Content.ReadAsStringAsync();
                var loginResponse = JsonConvert.DeserializeObject<FirebaseLoginResponse>(responseData);

                if (loginResponse?.localId == null)
                {
                    return AuthenticationResult.Failure("Error al procesar la respuesta de autenticación.");
                }

                // NUEVO: Verificar que el email esté verificado
                var userRecord = await FirebaseAuth.DefaultInstance.GetUserAsync(loginResponse.localId);
                if (!userRecord.EmailVerified)
                {
                    return AuthenticationResult.Failure("Debe verificar su correo electrónico antes de iniciar sesión. Revise su bandeja de entrada.");
                }

                // Verificar estado del empleado en Firestore
                var employeeDoc = await _firestore.Collection("empleados").Document(loginResponse.localId).GetSnapshotAsync();

                if (!employeeDoc.Exists)
                {
                    return AuthenticationResult.Failure("Cuenta no encontrada.");
                }

                var estado = employeeDoc.GetValue<string>("Estado");

                // NUEVO: Si el estado es "Pendiente" y el email está verificado, activar cuenta
                if (estado == "Pendiente" && userRecord.EmailVerified)
                {
                    var employeeRef = _firestore.Collection("empleados").Document(loginResponse.localId);
                    estado = await _firestore.RunTransactionAsync(async transaction =>
                    {
                        var current = await transaction.GetSnapshotAsync(employeeRef);
                        var version = await EmployeeMembershipVersion.ReadAsync(_firestore, transaction);
                        if (!current.Exists) return "";
                        var currentState = current.GetValue<string>("Estado");
                        if (currentState == "Pendiente")
                        {
                            transaction.Update(employeeRef, new Dictionary<string, object>
                            {
                                ["Estado"] = "Activo", ["EmailVerificado"] = true
                            });
                            EmployeeMembershipVersion.Advance(transaction, version);
                            return "Activo";
                        }
                        return currentState;
                    });
                }

                if (estado != "Activo")
                {
                    return AuthenticationResult.Failure("Cuenta inactiva, contacte con el administrador.");
                }

                var userInfo = new UserInfo
                {
                    Uid = loginResponse.localId,
                    Email = email,
                    Name = employeeDoc.GetValue<string>("Nombre"),
                    Role = employeeDoc.GetValue<string>("Rol")
                };

                await _auditService.LogSessionEvent(
                userId: userInfo.Uid,
                userEmail: userInfo.Email,
                action: "Inicio de sesión tradicional",
                targetId: userInfo.Uid,
                targetType: "Empleado");

                return AuthenticationResult.Success(userInfo);
            }
            catch (Exception)
            {
                return AuthenticationResult.Failure("Error al iniciar sesión. Por favor, intente de nuevo.");
            }
        }

        /// <summary>
        /// Registra un nuevo usuario en Firebase Authentication y Firestore.
        /// AHORA: Envía email de verificación en lugar de autenticar automáticamente.
        /// </summary>
        /// <param name="request">Datos de registro del usuario.</param>
        /// <returns>Resultado de la operación de registro.</returns>
        public async Task<AuthenticationResult> RegisterUserAsync(RegisterRequest request)
        {
            try
            {
                // 1. Crear usuario en Firebase Authentication
                var userRecordArgs = new UserRecordArgs
                {
                    Email = request.Email,
                    Password = request.Password,
                    DisplayName = request.NombreCompleto,
                    EmailVerified = false
                };

                var userRecord = await FirebaseAuth.DefaultInstance.CreateUserAsync(userRecordArgs);

                // 2. Guardar datos en Firestore con estado Pendiente
                var employeeData = new Dictionary<string, object>
        {
            { "Uid", userRecord.Uid },
            { "Nombre", request.NombreCompleto },
            { "Email", request.Email },
            { "Rol", "Empleado" },
            { "Estado", "Pendiente" },
            { "EmailVerificado", false }
        };

                var registeredRef = _firestore.Collection("empleados").Document(userRecord.Uid);
                var emailLockRef = _firestore.Collection(EmployeeEmailsCollection).Document(EmailLockId(request.Email));
                await TurnoService.RetryAborted(() => _firestore.RunTransactionAsync(async transaction =>
                {
                    await transaction.GetSnapshotAsync(registeredRef);
                    var emailLock = await transaction.GetSnapshotAsync(emailLockRef);
                    var version = await EmployeeMembershipVersion.ReadAsync(_firestore, transaction);
                    if (emailLock.Exists && emailLock.TryGetValue<string>("Uid", out var existingUid) && existingUid != userRecord.Uid)
                        throw new InvalidOperationException("El correo electrónico ya está registrado.");
                    transaction.Set(registeredRef, employeeData);
                    transaction.Set(emailLockRef, BuildEmailLockData(userRecord.Uid, request.Email));
                    EmployeeMembershipVersion.Advance(transaction, version);
                    return true;
                }));

                // 3. Disparar envío de email de verificación usando plantilla de Firebase
                try
                {
                    await TriggerFirebaseTemplateVerificationEmailAsync(request.Email, request.Password);
                }
                catch (Exception)
                {
                    Console.WriteLine("No se pudo enviar el correo de verificación.");
                    // No abortar el registro, solo log
                }

                // 4. Auditoría
                await _auditService.LogEvent(
                    userRecord.Uid,
                    request.Email,
                    "Registro de usuario (pendiente verificación)",
                    userRecord.Uid,
                    "Empleado", new(),
                    AuditCampos.CapturarEmpleado(await new PersonalService(_firestore).ObtenerEmpleado(userRecord.Uid) ?? throw new InvalidOperationException("Empleado no encontrado después de registrar.")));

                // 5. Devolver éxito sin autenticar
                return AuthenticationResult.Success(new UserInfo
                {
                    Uid = userRecord.Uid,
                    Email = request.Email,
                    Name = request.NombreCompleto,
                    Role = "Empleado"
                });
            }
            catch (FirebaseAuthException ex)
            {
                var errorCode = ex.AuthErrorCode.ToString();
                return AuthenticationResult.Failure($"Error al registrar el usuario: {GetFirebaseErrorMessage(errorCode)}");
            }
            catch (Exception)
            {
                return AuthenticationResult.Failure("Error al registrar el usuario. Por favor, intente de nuevo.");
            }
        }

        /// <summary>
        /// Envía un correo de recuperación de contraseña usando la plantilla de Firebase.
        /// </summary>
        /// <param name="email">Email del usuario que solicita recuperar la contraseña.</param>
        /// <returns>Resultado de la operación.</returns>
        public static bool IsValidPasswordResetEmail(string? email)
        {
            if (string.IsNullOrWhiteSpace(email)) return false;
            return System.Text.RegularExpressions.Regex.IsMatch(email.Trim(), @"^[^@\s]+@[^@\s]+\.[^@\s]+$");
        }

        public async Task<AuthenticationResult> SendPasswordResetEmailAsync(string email)
        {
            if (!IsValidPasswordResetEmail(email))
                return AuthenticationResult.Failure("Por favor, ingrese un correo electrónico válido.");

            email = email.Trim();
            try
            {
                var resetPayload = new
                {
                    requestType = "PASSWORD_RESET",
                    email = email
                };

                var resetContent = new StringContent(
                    JsonConvert.SerializeObject(resetPayload),
                    Encoding.UTF8,
                    "application/json");

                var resetUri = Firebase.Security.LocalEmulatorSettings.IdentityToolkitUrl(_configuration["LocalEmulators:Enabled"] == "true", "sendOobCode", _firebaseApiKey);
                var resetResponse = await _httpClient.PostAsync(resetUri, resetContent);

                if (!resetResponse.IsSuccessStatusCode)
                {
                    if (resetResponse.StatusCode != System.Net.HttpStatusCode.BadRequest)
                        return AuthenticationResult.Failure("Error al enviar el correo de recuperación. Por favor, intente de nuevo.");

                    var errorResponse = await resetResponse.Content.ReadAsStringAsync();
                    var firebaseError = JsonConvert.DeserializeObject<FirebaseErrorResponse>(errorResponse);
                    var errorCode = firebaseError?.error?.message?.Split(' ').FirstOrDefault();
                    if (errorCode != "EMAIL_NOT_FOUND")
                        return AuthenticationResult.Failure("Error al enviar el correo de recuperación. Por favor, intente de nuevo.");
                }

                Console.WriteLine("Solicitud de recuperación de contraseña procesada.");
                return AuthenticationResult.Success(new UserInfo
                {
                    Uid = "",
                    Email = email,
                    Name = "",
                    Role = ""
                });
            }
            catch (Exception)
            {
                Console.WriteLine("No se pudo procesar el correo de recuperación.");
                return AuthenticationResult.Failure("Error al enviar el correo de recuperación. Por favor, intente de nuevo.");
            }
        }
        #endregion

        #region Autenticación con Google

        /// <summary>
        /// Verifica un token de Google y autentica al usuario.
        /// </summary>
        /// <param name="idToken">Token de ID de Google.</param>
        /// <returns>Resultado de la operación de autenticación.</returns>
        public async Task<AuthenticationResult> AuthenticateWithGoogleAsync(string idToken)
        {
            if (_configuration["LocalEmulators:Enabled"] == "true")
                return AuthenticationResult.Failure("El inicio de sesión con Google no está disponible en el entorno local.");
            try
            {
                var (uid, email, displayName) = await _verifyGoogleToken(idToken);
                var resolvedName = string.IsNullOrWhiteSpace(displayName) ? email.Split('@')[0] : displayName.Trim();

                var employeesCollection = _firestore.Collection("empleados");
                var employeeDoc = await employeesCollection.Document(uid).GetSnapshotAsync();

                string role;
                string estado;

                if (!employeeDoc.Exists)
                {
                    var emailLockRef = _firestore.Collection(EmployeeEmailsCollection).Document(EmailLockId(email));
                    var existingEmployee = await FindExistingEmployeeByEmailAsync(employeesCollection, emailLockRef, email);

                    if (existingEmployee != null)
                    {
                        var targetRef = employeesCollection.Document(uid);
                        var migration = await TurnoService.RetryAborted(() => _firestore.RunTransactionAsync(async transaction =>
                        {
                            var target = await transaction.GetSnapshotAsync(targetRef);
                            var source = await transaction.GetSnapshotAsync(existingEmployee.Reference);
                            var emailLock = await transaction.GetSnapshotAsync(emailLockRef);
                            var version = await EmployeeMembershipVersion.ReadAsync(_firestore, transaction);
                            if (!source.Exists || target.Exists)
                                return (Status: "Conflict", Role: "", Name: "", Before: (Dictionary<string, string>?)null, After: (Dictionary<string, string>?)null);
                            if (emailLock.Exists && emailLock.TryGetValue<string>("Uid", out var lockUid) && lockUid != existingEmployee.Id)
                                return (Status: "Conflict", Role: "", Name: "", Before: null, After: null);

                            var sourceData = source.ToDictionary();
                            var sourceEstado = sourceData.TryGetValue("Estado", out var est) ? est?.ToString() ?? "" : "";
                            var sourceEmail = sourceData.TryGetValue("Email", out var em) ? em?.ToString() ?? "" : "";
                            var sourceRol = sourceData.TryGetValue("Rol", out var rl) ? rl?.ToString() ?? "Empleado" : "Empleado";

                            if (!string.Equals(sourceEstado, "Activo", StringComparison.Ordinal))
                                return (Status: "Inactive", Role: sourceRol, Name: "", Before: null, After: null);
                            if (!string.Equals(sourceEmail, email, StringComparison.OrdinalIgnoreCase))
                                return (Status: "Conflict", Role: "", Name: "", Before: null, After: null);

                            var migratedEmployee = new Dictionary<string, object>(sourceData)
                            {
                                ["Uid"] = uid,
                                ["Email"] = email,
                                ["EmailVerificado"] = true
                            };
                            var existingNombre = sourceData.TryGetValue("Nombre", out var nb) ? nb?.ToString() ?? "" : "";
                            var finalName = !string.IsNullOrWhiteSpace(displayName)
                                ? displayName.Trim()
                                : (!string.IsNullOrWhiteSpace(existingNombre) ? existingNombre : email.Split('@')[0]);
                            migratedEmployee["Nombre"] = finalName;

                            var beforeAudit = AuditCampos.CapturarEmpleado(MapEmpleadoFromData(source.Id, sourceData));
                            var afterAudit = AuditCampos.CapturarEmpleado(MapEmpleadoFromData(uid, migratedEmployee));

                            transaction.Delete(existingEmployee.Reference);
                            transaction.Set(targetRef, migratedEmployee);
                            transaction.Set(emailLockRef, BuildEmailLockData(uid, email));
                            EmployeeMembershipVersion.Advance(transaction, version);
                            return (Status: "Migrated", Role: sourceRol, Name: finalName, Before: beforeAudit, After: afterAudit);
                        }));

                        if (migration.Status == "Inactive")
                            return AuthenticationResult.Failure("Su cuenta está inactiva. Por favor, contacte al administrador.");
                        if (migration.Status != "Migrated")
                            return AuthenticationResult.Failure("Error al autenticar con Google. Por favor, intente de nuevo.");

                        role = migration.Role;
                        resolvedName = migration.Name;
                        PersonalService.InvalidateAllAuthCaches();

                        await _auditService.LogEvent(uid, email, "Migración a Google Auth", uid, "Empleado",
                            migration.Before!, migration.After!);
                    }
                    else
                    {
                        // Crear nuevo empleado
                        role = "Empleado";
                        estado = "Activo";

                        var newEmployee = new Dictionary<string, object>
                        {
                            { "Uid", uid },
                            { "Nombre", resolvedName },
                            { "Email", email },
                            { "Rol", role },
                            { "Estado", estado },
                            { "EmailVerificado", true }
                        };
                        var targetRef = employeesCollection.Document(uid);
                        if (BeforeGoogleProvisioningTransaction != null) await BeforeGoogleProvisioningTransaction();
                        var created = await TurnoService.RetryAborted(() => _firestore.RunTransactionAsync(async transaction =>
                        {
                            var target = await transaction.GetSnapshotAsync(targetRef);
                            var emailLock = await transaction.GetSnapshotAsync(emailLockRef);
                            var existingByEmail = await transaction.GetSnapshotAsync(employeesCollection.WhereEqualTo("Email", email));
                            var version = await EmployeeMembershipVersion.ReadAsync(_firestore, transaction);
                            if (target.Exists || emailLock.Exists || existingByEmail.Count > 0) return false;
                            transaction.Set(targetRef, newEmployee);
                            transaction.Create(emailLockRef, BuildEmailLockData(uid, email));
                            EmployeeMembershipVersion.Advance(transaction, version);
                            return true;
                        }));
                        if (!created) return AuthenticationResult.Failure("Error al autenticar con Google. Por favor, intente de nuevo.");

                        await _auditService.LogEvent(uid, email, "Registro con Google", uid, "Empleado", new(),
                            AuditCampos.CapturarEmpleado(MapEmpleadoFromData(uid, newEmployee)));
                    }
                }
                else
                {
                    // Empleado ya existe
                    role = employeeDoc.GetValue<string>("Rol");
                    estado = employeeDoc.GetValue<string>("Estado");

                    if (estado != "Activo")
                    {
                        return AuthenticationResult.Failure("Su cuenta está inactiva. Por favor, contacte al administrador.");
                    }

                    if (string.IsNullOrWhiteSpace(displayName) &&
                        employeeDoc.TryGetValue<string>("Nombre", out var storedName) &&
                        !string.IsNullOrWhiteSpace(storedName))
                    {
                        resolvedName = storedName;
                    }
                }

                var userInfo = new UserInfo
                {
                    Uid = uid,
                    Email = email,
                    Name = resolvedName,
                    Role = role
                };

                // Registrar evento de auditoría
                await _auditService.LogSessionEvent(
                userId: uid,
                userEmail: email,
                action: "Inicio de sesión con Google",
                targetId: uid,
                targetType: "Empleado");

                return AuthenticationResult.Success(userInfo);
            }
            catch (Firebase.Auth.FirebaseAuthException)
            {
                return AuthenticationResult.Failure("Error de autenticación. Por favor, intente de nuevo.");
            }
            catch (Exception)
            {
                return AuthenticationResult.Failure("Error al autenticar con Google. Por favor, intente de nuevo.");
            }
        }
        #endregion

        #region Utilidades

        private const string EmployeeEmailsCollection = "empleados_emails";

        private static string NormalizeEmail(string email) => email.Trim().ToLowerInvariant();

        private static string EmailLockId(string email) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(NormalizeEmail(email))));

        private static Dictionary<string, object> BuildEmailLockData(string uid, string email) => new()
        {
            ["Uid"] = uid,
            ["Email"] = email.Trim(),
            ["NormalizedEmail"] = NormalizeEmail(email)
        };

        private static async Task<DocumentSnapshot?> FindExistingEmployeeByEmailAsync(
            CollectionReference employeesCollection, DocumentReference emailLockRef, string email)
        {
            var lockDoc = await emailLockRef.GetSnapshotAsync();
            if (lockDoc.Exists && lockDoc.TryGetValue<string>("Uid", out var ownerUid) && !string.IsNullOrWhiteSpace(ownerUid))
            {
                var ownerDoc = await employeesCollection.Document(ownerUid).GetSnapshotAsync();
                if (ownerDoc.Exists) return ownerDoc;
            }

            var exactSnapshot = await employeesCollection.WhereEqualTo("Email", email).GetSnapshotAsync();
            if (exactSnapshot.Count > 0) return exactSnapshot.Documents[0];

            var allEmployees = await employeesCollection.GetSnapshotAsync();
            return allEmployees.Documents.FirstOrDefault(d =>
                d.TryGetValue<string>("Email", out var docEmail) &&
                string.Equals(docEmail?.Trim(), email.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        private static Empleado MapEmpleadoFromData(string id, IReadOnlyDictionary<string, object> data) => new()
        {
            Id = id,
            NombreCompleto = data.TryGetValue("Nombre", out var n) ? n?.ToString() ?? "" : "",
            Email = data.TryGetValue("Email", out var e) ? e?.ToString() ?? "" : "",
            Rol = data.TryGetValue("Rol", out var r) ? r?.ToString() ?? "" : "",
            Estado = data.TryGetValue("Estado", out var s) ? s?.ToString() ?? "" : ""
        };

        private static async Task<(string Uid, string Email, string Name)> VerifyGoogleTokenAsync(string idToken)
        {
            var token = await FirebaseAuth.DefaultInstance.VerifyIdTokenAsync(idToken);
            if (!token.Claims.TryGetValue("email", out var emailObj) || string.IsNullOrWhiteSpace(emailObj?.ToString()))
                throw new InvalidOperationException("Google token missing email claim.");

            var email = emailObj.ToString()!.Trim();
            var verified = token.Claims.TryGetValue("email_verified", out var verifiedObj) &&
                           (verifiedObj is true || string.Equals(verifiedObj?.ToString(), "true", StringComparison.OrdinalIgnoreCase));
            if (!verified)
                throw new InvalidOperationException("Google email is not verified.");

            var name = token.Claims.TryGetValue("name", out var nameObj) && !string.IsNullOrWhiteSpace(nameObj?.ToString())
                ? nameObj.ToString()!.Trim()
                : email.Split('@')[0];

            return (token.Uid, email, name);
        }

        /// <summary>
        /// Firma en Firebase REST para obtener idToken y dispara el envío del correo
        /// usando la plantilla configurada en Authentication.
        /// No autentica al usuario en tu aplicación.
        /// </summary>
        /// <param name="email">Email del usuario.</param>
        /// <param name="plainPassword">Contraseña en texto plano.</param>
        private async Task TriggerFirebaseTemplateVerificationEmailAsync(string email, string plainPassword)
        {
            // 1. Sign in técnico para obtener idToken (no genera cookie de tu app)
            var signInPayload = new
            {
                email = email,
                password = plainPassword,
                returnSecureToken = true
            };

            var signInContent = new StringContent(
                JsonConvert.SerializeObject(signInPayload),
                Encoding.UTF8,
                "application/json");

            var signInUri = Firebase.Security.LocalEmulatorSettings.IdentityToolkitUrl(_configuration["LocalEmulators:Enabled"] == "true", "signInWithPassword", _firebaseApiKey);
            var signInResponse = await _httpClient.PostAsync(signInUri, signInContent);

            if (!signInResponse.IsSuccessStatusCode)
            {
                throw new InvalidOperationException("No fue posible validar la cuenta para enviar el correo de verificación.");
            }

            var signInJson = await signInResponse.Content.ReadAsStringAsync();
            dynamic signInObj = JsonConvert.DeserializeObject(signInJson);
            string idToken = signInObj.idToken;

            if (string.IsNullOrWhiteSpace(idToken))
                throw new Exception("No se obtuvo idToken para verificación.");

            // 2. Enviar la verificación (usa plantilla de Firebase)
            var continueUrl = ResolverUrlPostVerificacion();
            object verifyPayload = string.IsNullOrWhiteSpace(continueUrl)
                ? new { requestType = "VERIFY_EMAIL", idToken = idToken }
                : new { requestType = "VERIFY_EMAIL", idToken = idToken, continueUrl = continueUrl };

            var verifyContent = new StringContent(
                JsonConvert.SerializeObject(verifyPayload),
                Encoding.UTF8,
                "application/json");

            var verifyUri = Firebase.Security.LocalEmulatorSettings.IdentityToolkitUrl(_configuration["LocalEmulators:Enabled"] == "true", "sendOobCode", _firebaseApiKey);
            var verifyResponse = await _httpClient.PostAsync(verifyUri, verifyContent);

            if (!verifyResponse.IsSuccessStatusCode)
            {
                throw new InvalidOperationException("No fue posible solicitar el correo de verificación.");
            }

            Console.WriteLine("Correo de verificación enviado mediante plantilla Firebase.");
        }

        private string? ResolverUrlPostVerificacion()
        {
            var rawOrigin = new[]
            {
                _configuration["APP_URL"],
                _configuration["FRONTEND_URL"],
                _configuration["Insumos:PublicOrigin"],
                _configuration["Firebase:EmailVerificationUrl"]
            }.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();

            if (string.IsNullOrWhiteSpace(rawOrigin) || !Uri.TryCreate(rawOrigin, UriKind.Absolute, out var uri))
                return null;

            return uri.AbsolutePath is "/" or ""
                ? $"{uri.GetLeftPart(UriPartial.Authority)}/login?verified=true"
                : uri.ToString();
        }

        /// <summary>
        /// Confirma el código oobCode de verificación de correo en Firebase Identity Toolkit
        /// y promueve la cuenta de Pendiente a Activo cuando corresponde.
        /// </summary>
        public async Task<(bool IsSuccess, string? ErrorMessage)> ConfirmEmailVerificationAsync(string oobCode)
        {
            if (string.IsNullOrWhiteSpace(oobCode))
                return (false, "El enlace de verificación no es válido o ha expirado.");

            var payload = new { oobCode = oobCode.Trim() };
            var content = new StringContent(
                JsonConvert.SerializeObject(payload),
                Encoding.UTF8,
                "application/json");

            var uri = Firebase.Security.LocalEmulatorSettings.IdentityToolkitUrl(
                _configuration["LocalEmulators:Enabled"] == "true",
                "update",
                _firebaseApiKey);
            var response = await _httpClient.PostAsync(uri, content);
            if (!response.IsSuccessStatusCode)
                return (false, "El enlace de verificación no es válido o ha expirado.");

            try
            {
                var body = await response.Content.ReadAsStringAsync();
                dynamic? parsed = JsonConvert.DeserializeObject(body);
                string? uid = parsed?.localId;
                if (!string.IsNullOrWhiteSpace(uid))
                {
                    var empRef = _firestore.Collection("empleados").Document(uid);
                    var snapshot = await empRef.GetSnapshotAsync();
                    if (snapshot.Exists &&
                        snapshot.TryGetValue<string>("Estado", out var estado) &&
                        string.Equals(estado, "Pendiente", StringComparison.OrdinalIgnoreCase))
                    {
                        await empRef.UpdateAsync("Estado", "Activo");
                    }
                }
            }
            catch
            {
                // Best-effort promotion; AuthenticateWithEmailAsync also promotes on first login.
            }

            return (true, null);
        }

        /// <summary>
        /// Crea los claims de autenticación para un usuario, incluyendo un claim
        /// por cada permiso válido de su rol activo.
        /// </summary>
        /// <param name="userInfo">Información del usuario.</param>
        /// <param name="permisos">Permisos del rol activo.</param>
        /// <returns>Lista de claims.</returns>
        public List<Claim> CreateUserClaims(UserInfo userInfo, IEnumerable<string>? permisos = null)
        {
            var claims = new List<Claim>
            {
                new Claim(ClaimTypes.NameIdentifier, userInfo.Uid),
                new Claim(ClaimTypes.Name, userInfo.Name),
                new Claim(ClaimTypes.Email, userInfo.Email),
                new Claim(ClaimTypes.Role, userInfo.Role)
            };

            foreach (var permiso in RolCatalogo.NormalizarPermisos(permisos))
            {
                claims.Add(new Claim(Firebase.Security.PermisoClaim.Tipo, permiso));
            }

            return claims;
        }

        /// <summary>
        /// Traduce códigos de error de Firebase a mensajes en español.
        /// </summary>
        /// <param name="errorCode">Código de error de Firebase.</param>
        /// <returns>Mensaje de error en español.</returns>
        private string GetFirebaseErrorMessage(string errorCode)
        {
            return errorCode switch
            {
                "EMAIL_EXISTS" => "El correo electrónico ya está registrado.",
                "INVALID_PASSWORD" => "La contraseña es incorrecta.",
                "INVALID_EMAIL" => "El correo electrónico no es válido.",
                "USER_DISABLED" => "La cuenta ha sido deshabilitada por un administrador.",
                "EMAIL_NOT_FOUND" => "No existe ninguna cuenta con este correo electrónico.",
                "OPERATION_NOT_ALLOWED" => "Operación no permitida.",
                "TOO_MANY_ATTEMPTS_TRY_LATER" => "Demasiados intentos fallidos. Inténtalo más tarde.",
                "INVALID_LOGIN_CREDENTIALS" => "Credenciales de inicio de sesión inválidas.",
                _ => "Se ha producido un error al procesar la solicitud."
            };
        }
        #endregion
    }

    /// <summary>
    /// Resultado de una operación de autenticación.
    /// </summary>
    public class AuthenticationResult
    {
        /// <summary>
        /// Indica si la operación fue exitosa.
        /// </summary>
        public bool IsSuccess { get; private set; }

        /// <summary>
        /// Mensaje de error si la operación falló.
        /// </summary>
        public string? ErrorMessage { get; private set; }

        /// <summary>
        /// Información del usuario si la operación fue exitosa.
        /// </summary>
        public UserInfo? UserInfo { get; private set; }

        private AuthenticationResult() { }

        /// <summary>
        /// Crea un resultado exitoso.
        /// </summary>
        /// <param name="userInfo">Información del usuario.</param>
        /// <returns>Resultado exitoso.</returns>
        public static AuthenticationResult Success(UserInfo userInfo)
        {
            return new AuthenticationResult
            {
                IsSuccess = true,
                UserInfo = userInfo
            };
        }

        /// <summary>
        /// Crea un resultado fallido.
        /// </summary>
        /// <param name="errorMessage">Mensaje de error.</param>
        /// <returns>Resultado fallido.</returns>
        public static AuthenticationResult Failure(string errorMessage)
        {
            return new AuthenticationResult
            {
                IsSuccess = false,
                ErrorMessage = errorMessage
            };
        }
    }

    /// <summary>
    /// Información básica del usuario autenticado.
    /// </summary>
    public class UserInfo
    {
        /// <summary>
        /// Identificador único del usuario.
        /// </summary>
        public required string Uid { get; set; }

        /// <summary>
        /// Email del usuario.
        /// </summary>
        public required string Email { get; set; }

        /// <summary>
        /// Nombre completo del usuario.
        /// </summary>
        public required string Name { get; set; }

        /// <summary>
        /// Rol del usuario en el sistema.
        /// </summary>
        public required string Role { get; set; }
    }
}
