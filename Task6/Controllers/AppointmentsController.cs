using System.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Task6.DTOs;

namespace Task6.Controllers;

[ApiController]
[Route("api/[controller]")]
public class AppointmentsController : ControllerBase
{
    private static readonly string[] AllowedStatuses = ["Scheduled", "Completed", "Cancelled"];
    private readonly string _connectionString;

    public AppointmentsController(IConfiguration configuration)
    {
        _connectionString = configuration.GetConnectionString("DefaultConnection")
                            ?? throw new InvalidOperationException("Missing connection string 'DefaultConnection'.");
    }

    [HttpGet]
    public async Task<ActionResult<IEnumerable<AppointmentListDto>>> GetAppointments(
        [FromQuery] string? status,
        [FromQuery] string? patientLastName,
        [FromQuery] int? idDoctor)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();

        await using var command = new SqlCommand("""
            SELECT
                a.IdAppointment,
                a.AppointmentDate,
                a.Status,
                a.Reason,
                p.FirstName + N' ' + p.LastName AS PatientFullName,
                p.Email AS PatientEmail
            FROM dbo.Appointments a
            JOIN dbo.Patients p ON p.IdPatient = a.IdPatient
            WHERE (@Status IS NULL OR a.Status = @Status)
              AND (@PatientLastName IS NULL OR p.LastName = @PatientLastName)
              AND (@IdDoctor IS NULL OR a.IdDoctor = @IdDoctor)
            ORDER BY a.AppointmentDate;
            """, connection);

        command.Parameters.Add("@Status", SqlDbType.NVarChar, 30).Value =
            string.IsNullOrWhiteSpace(status) ? DBNull.Value : status.Trim();
        command.Parameters.Add("@PatientLastName", SqlDbType.NVarChar, 80).Value =
            string.IsNullOrWhiteSpace(patientLastName) ? DBNull.Value : patientLastName.Trim();
        command.Parameters.Add("@IdDoctor", SqlDbType.Int).Value =
            idDoctor.HasValue ? idDoctor.Value : DBNull.Value;

        var appointments = new List<AppointmentListDto>();
        await using var reader = await command.ExecuteReaderAsync();

        while (await reader.ReadAsync())
        {
            appointments.Add(new AppointmentListDto
            {
                IdAppointment = reader.GetInt32(reader.GetOrdinal("IdAppointment")),
                AppointmentDate = reader.GetDateTime(reader.GetOrdinal("AppointmentDate")),
                Status = reader.GetString(reader.GetOrdinal("Status")),
                Reason = reader.GetString(reader.GetOrdinal("Reason")),
                PatientFullName = reader.GetString(reader.GetOrdinal("PatientFullName")),
                PatientEmail = reader.GetString(reader.GetOrdinal("PatientEmail"))
            });
        }

        return Ok(appointments);
    }

    [HttpGet("{idAppointment:int}")]
    public async Task<ActionResult<AppointmentDetailsDto>> GetAppointmentById(int idAppointment)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();

        var appointment = await GetAppointmentDetailsAsync(idAppointment, connection);
        if (appointment is null)
        {
            return NotFound(new ErrorResponseDto { Message = "Appointment not found." });
        }

        return Ok(appointment);
    }

    [HttpPost]
    public async Task<ActionResult<AppointmentDetailsDto>> CreateAppointment([FromBody] CreateAppointmentRequestDto request)
    {
        var validationError = ValidateCreateRequest(request);
        if (validationError is not null)
        {
            return validationError;
        }

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();

        if (!await IsActivePatientAsync(request.IdPatient, connection, transaction))
        {
            return BadRequest(new ErrorResponseDto { Message = "Patient does not exist or is inactive." });
        }

        if (!await IsActiveDoctorAsync(request.IdDoctor, connection, transaction))
        {
            return BadRequest(new ErrorResponseDto { Message = "Doctor does not exist or is inactive." });
        }

        if (await DoctorHasConflictAsync(request.IdDoctor, request.AppointmentDate, null, connection, transaction))
        {
            return Conflict(new ErrorResponseDto { Message = "The doctor already has a scheduled appointment at that time." });
        }

        await using var command = new SqlCommand("""
            INSERT INTO dbo.Appointments (IdPatient, IdDoctor, AppointmentDate, Status, Reason)
            OUTPUT INSERTED.IdAppointment
            VALUES (@IdPatient, @IdDoctor, @AppointmentDate, N'Scheduled', @Reason);
            """, connection, transaction);

        command.Parameters.Add("@IdPatient", SqlDbType.Int).Value = request.IdPatient;
        command.Parameters.Add("@IdDoctor", SqlDbType.Int).Value = request.IdDoctor;
        command.Parameters.Add("@AppointmentDate", SqlDbType.DateTime2).Value = request.AppointmentDate;
        command.Parameters.Add("@Reason", SqlDbType.NVarChar, 250).Value = request.Reason.Trim();

        var insertedId = Convert.ToInt32(await command.ExecuteScalarAsync());
        await transaction.CommitAsync();

        var createdAppointment = await GetAppointmentByIdInternalAsync(insertedId);
        return CreatedAtAction(nameof(GetAppointmentById), new { idAppointment = insertedId }, createdAppointment);
    }

    [HttpPut("{idAppointment:int}")]
    public async Task<ActionResult<AppointmentDetailsDto>> UpdateAppointment(int idAppointment, [FromBody] UpdateAppointmentRequestDto request)
    {
        var validationError = ValidateUpdateRequest(request);
        if (validationError is not null)
        {
            return validationError;
        }

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();

        var existingAppointment = await GetAppointmentStateAsync(idAppointment, connection, transaction);
        if (existingAppointment is null)
        {
            return NotFound(new ErrorResponseDto { Message = "Appointment not found." });
        }

        if (existingAppointment.Value.Status == "Completed" &&
            existingAppointment.Value.AppointmentDate != request.AppointmentDate)
        {
            return Conflict(new ErrorResponseDto { Message = "Completed appointments cannot have their date changed." });
        }

        if (!await IsActivePatientAsync(request.IdPatient, connection, transaction))
        {
            return BadRequest(new ErrorResponseDto { Message = "Patient does not exist or is inactive." });
        }

        if (!await IsActiveDoctorAsync(request.IdDoctor, connection, transaction))
        {
            return BadRequest(new ErrorResponseDto { Message = "Doctor does not exist or is inactive." });
        }

        if (request.Status.Trim() == "Scheduled" &&
            await DoctorHasConflictAsync(request.IdDoctor, request.AppointmentDate, idAppointment, connection, transaction))
        {
            return Conflict(new ErrorResponseDto { Message = "The doctor already has a scheduled appointment at that time." });
        }

        await using var command = new SqlCommand("""
            UPDATE dbo.Appointments
            SET IdPatient = @IdPatient,
                IdDoctor = @IdDoctor,
                AppointmentDate = @AppointmentDate,
                Status = @Status,
                Reason = @Reason,
                InternalNotes = @InternalNotes
            WHERE IdAppointment = @IdAppointment;
            """, connection, transaction);

        command.Parameters.Add("@IdAppointment", SqlDbType.Int).Value = idAppointment;
        command.Parameters.Add("@IdPatient", SqlDbType.Int).Value = request.IdPatient;
        command.Parameters.Add("@IdDoctor", SqlDbType.Int).Value = request.IdDoctor;
        command.Parameters.Add("@AppointmentDate", SqlDbType.DateTime2).Value = request.AppointmentDate;
        command.Parameters.Add("@Status", SqlDbType.NVarChar, 30).Value = request.Status.Trim();
        command.Parameters.Add("@Reason", SqlDbType.NVarChar, 250).Value = request.Reason.Trim();
        command.Parameters.Add("@InternalNotes", SqlDbType.NVarChar, 500).Value =
            string.IsNullOrWhiteSpace(request.InternalNotes) ? DBNull.Value : request.InternalNotes.Trim();

        await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();

        var updatedAppointment = await GetAppointmentByIdInternalAsync(idAppointment);
        return Ok(updatedAppointment);
    }

    [HttpDelete("{idAppointment:int}")]
    public async Task<IActionResult> DeleteAppointment(int idAppointment)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();

        var existingAppointment = await GetAppointmentStateAsync(idAppointment, connection, transaction);
        if (existingAppointment is null)
        {
            return NotFound(new ErrorResponseDto { Message = "Appointment not found." });
        }

        if (existingAppointment.Value.Status == "Completed")
        {
            return Conflict(new ErrorResponseDto { Message = "Completed appointments cannot be deleted." });
        }

        await using var command = new SqlCommand("""
            DELETE FROM dbo.Appointments
            WHERE IdAppointment = @IdAppointment;
            """, connection, transaction);

        command.Parameters.Add("@IdAppointment", SqlDbType.Int).Value = idAppointment;

        await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();

        return NoContent();
    }

    private ActionResult? ValidateCreateRequest(CreateAppointmentRequestDto request)
    {
        if (request.IdPatient <= 0)
        {
            return BadRequest(new ErrorResponseDto { Message = "IdPatient must be greater than 0." });
        }

        if (request.IdDoctor <= 0)
        {
            return BadRequest(new ErrorResponseDto { Message = "IdDoctor must be greater than 0." });
        }

        if (request.AppointmentDate <= DateTime.UtcNow)
        {
            return BadRequest(new ErrorResponseDto { Message = "AppointmentDate cannot be in the past." });
        }

        if (string.IsNullOrWhiteSpace(request.Reason))
        {
            return BadRequest(new ErrorResponseDto { Message = "Reason is required." });
        }

        if (request.Reason.Trim().Length > 250)
        {
            return BadRequest(new ErrorResponseDto { Message = "Reason cannot exceed 250 characters." });
        }

        return null;
    }

    private ActionResult? ValidateUpdateRequest(UpdateAppointmentRequestDto request)
    {
        if (request.IdPatient <= 0)
        {
            return BadRequest(new ErrorResponseDto { Message = "IdPatient must be greater than 0." });
        }

        if (request.IdDoctor <= 0)
        {
            return BadRequest(new ErrorResponseDto { Message = "IdDoctor must be greater than 0." });
        }

        if (string.IsNullOrWhiteSpace(request.Reason))
        {
            return BadRequest(new ErrorResponseDto { Message = "Reason is required." });
        }

        if (request.Reason.Trim().Length > 250)
        {
            return BadRequest(new ErrorResponseDto { Message = "Reason cannot exceed 250 characters." });
        }

        if (string.IsNullOrWhiteSpace(request.Status) || !AllowedStatuses.Contains(request.Status.Trim()))
        {
            return BadRequest(new ErrorResponseDto { Message = "Status must be one of: Scheduled, Completed, Cancelled." });
        }

        if (!string.IsNullOrWhiteSpace(request.InternalNotes) && request.InternalNotes.Trim().Length > 500)
        {
            return BadRequest(new ErrorResponseDto { Message = "InternalNotes cannot exceed 500 characters." });
        }

        return null;
    }

    private async Task<AppointmentDetailsDto?> GetAppointmentByIdInternalAsync(int idAppointment)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        return await GetAppointmentDetailsAsync(idAppointment, connection);
    }

    private static async Task<AppointmentDetailsDto?> GetAppointmentDetailsAsync(
        int idAppointment,
        SqlConnection connection,
        SqlTransaction? transaction = null)
    {
        await using var command = new SqlCommand("""
            SELECT
                a.IdAppointment,
                a.IdPatient,
                a.IdDoctor,
                a.AppointmentDate,
                a.Status,
                a.Reason,
                a.InternalNotes,
                a.CreatedAt,
                p.FirstName + N' ' + p.LastName AS PatientFullName,
                p.Email AS PatientEmail,
                p.PhoneNumber AS PatientPhoneNumber,
                d.FirstName + N' ' + d.LastName AS DoctorFullName,
                d.LicenseNumber AS DoctorLicenseNumber,
                s.Name AS DoctorSpecialization
            FROM dbo.Appointments a
            JOIN dbo.Patients p ON p.IdPatient = a.IdPatient
            JOIN dbo.Doctors d ON d.IdDoctor = a.IdDoctor
            JOIN dbo.Specializations s ON s.IdSpecialization = d.IdSpecialization
            WHERE a.IdAppointment = @IdAppointment;
            """, connection, transaction);

        command.Parameters.Add("@IdAppointment", SqlDbType.Int).Value = idAppointment;

        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            return null;
        }

        var internalNotesOrdinal = reader.GetOrdinal("InternalNotes");

        return new AppointmentDetailsDto
        {
            IdAppointment = reader.GetInt32(reader.GetOrdinal("IdAppointment")),
            IdPatient = reader.GetInt32(reader.GetOrdinal("IdPatient")),
            IdDoctor = reader.GetInt32(reader.GetOrdinal("IdDoctor")),
            AppointmentDate = reader.GetDateTime(reader.GetOrdinal("AppointmentDate")),
            Status = reader.GetString(reader.GetOrdinal("Status")),
            Reason = reader.GetString(reader.GetOrdinal("Reason")),
            InternalNotes = reader.IsDBNull(internalNotesOrdinal) ? null : reader.GetString(internalNotesOrdinal),
            CreatedAt = reader.GetDateTime(reader.GetOrdinal("CreatedAt")),
            PatientFullName = reader.GetString(reader.GetOrdinal("PatientFullName")),
            PatientEmail = reader.GetString(reader.GetOrdinal("PatientEmail")),
            PatientPhoneNumber = reader.GetString(reader.GetOrdinal("PatientPhoneNumber")),
            DoctorFullName = reader.GetString(reader.GetOrdinal("DoctorFullName")),
            DoctorLicenseNumber = reader.GetString(reader.GetOrdinal("DoctorLicenseNumber")),
            DoctorSpecialization = reader.GetString(reader.GetOrdinal("DoctorSpecialization"))
        };
    }

    private static async Task<(string Status, DateTime AppointmentDate)?> GetAppointmentStateAsync(
        int idAppointment,
        SqlConnection connection,
        SqlTransaction? transaction = null)
    {
        await using var command = new SqlCommand("""
            SELECT Status, AppointmentDate
            FROM dbo.Appointments
            WHERE IdAppointment = @IdAppointment;
            """, connection, transaction);

        command.Parameters.Add("@IdAppointment", SqlDbType.Int).Value = idAppointment;

        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            return null;
        }

        return (
            reader.GetString(reader.GetOrdinal("Status")),
            reader.GetDateTime(reader.GetOrdinal("AppointmentDate"))
        );
    }

    private static async Task<bool> IsActivePatientAsync(
        int idPatient,
        SqlConnection connection,
        SqlTransaction? transaction = null)
    {
        await using var command = new SqlCommand("""
            SELECT COUNT(1)
            FROM dbo.Patients
            WHERE IdPatient = @IdPatient
              AND IsActive = 1;
            """, connection, transaction);

        command.Parameters.Add("@IdPatient", SqlDbType.Int).Value = idPatient;
        return Convert.ToInt32(await command.ExecuteScalarAsync()) == 1;
    }

    private static async Task<bool> IsActiveDoctorAsync(
        int idDoctor,
        SqlConnection connection,
        SqlTransaction? transaction = null)
    {
        await using var command = new SqlCommand("""
            SELECT COUNT(1)
            FROM dbo.Doctors
            WHERE IdDoctor = @IdDoctor
              AND IsActive = 1;
            """, connection, transaction);

        command.Parameters.Add("@IdDoctor", SqlDbType.Int).Value = idDoctor;
        return Convert.ToInt32(await command.ExecuteScalarAsync()) == 1;
    }

    private static async Task<bool> DoctorHasConflictAsync(
        int idDoctor,
        DateTime appointmentDate,
        int? appointmentToIgnore,
        SqlConnection connection,
        SqlTransaction? transaction = null)
    {
        await using var command = new SqlCommand("""
            SELECT COUNT(1)
            FROM dbo.Appointments
            WHERE IdDoctor = @IdDoctor
              AND AppointmentDate = @AppointmentDate
              AND Status = N'Scheduled'
              AND (@AppointmentToIgnore IS NULL OR IdAppointment <> @AppointmentToIgnore);
            """, connection, transaction);

        command.Parameters.Add("@IdDoctor", SqlDbType.Int).Value = idDoctor;
        command.Parameters.Add("@AppointmentDate", SqlDbType.DateTime2).Value = appointmentDate;
        command.Parameters.Add("@AppointmentToIgnore", SqlDbType.Int).Value =
            appointmentToIgnore.HasValue ? appointmentToIgnore.Value : DBNull.Value;

        return Convert.ToInt32(await command.ExecuteScalarAsync()) > 0;
    }
}
