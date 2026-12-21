using System.Security.Claims;
using App_API.Models;
using App_API.Services;
using App_API.Utilities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Azure.Data.Tables;

namespace App_API.Controllers
{
    [Authorize]
    [Route("api/userprofile")]
    [ApiController]
    public class UserProfileController : ControllerBase
    {
        private readonly TableClient _peopleClient;

        public UserProfileController(TableClientFactory tableFactory)
        {
            _peopleClient = tableFactory.GetClient(TableNames.tblPeople);
        }

        private string GetUserOid()
        {
            // Entra ID uses "oid" claim for object identifier
            return User.FindFirst("oid")?.Value
                ?? User.FindFirst("http://schemas.microsoft.com/identity/claims/objectidentifier")?.Value
                ?? string.Empty;
        }

        /// <summary>
        /// Get the authenticated user's profile. Creates a profile if one doesn't exist.
        /// </summary>
        [HttpGet]
        public async Task<ActionResult> Get()
        {
            var userOid = GetUserOid();
            if (string.IsNullOrEmpty(userOid))
                return Unauthorized("Unable to determine user identity from token.");

            // Query for existing profile by EntraOid
            TableEntity? existingEntity = null;
            await foreach (var entity in _peopleClient.QueryAsync<TableEntity>(filter: $"EntraOid eq '{userOid}'", maxPerPage: 1))
            {
                existingEntity = entity;
                break;
            }

            if (existingEntity == null)
            {
                // Create a minimal profile for the user
                var newEntity = new TableEntity("personOverview", Guid.NewGuid().ToString("D"))
                {
                    { "FirstName", string.Empty },
                    { "Surname", string.Empty },
                    { "Country", string.Empty },
                    { "Region", string.Empty },
                    { "EntraOid", userOid },
                    { "CompetitorLicense", string.Empty },
                    { "MarshalLicense", string.Empty },
                    { "FlagCode", string.Empty }
                };
                await _peopleClient.AddEntityAsync(newEntity);

                return Ok(new
                {
                    personRowKey = newEntity.RowKey,
                    firstName = string.Empty,
                    surname = string.Empty,
                    country = string.Empty,
                    region = string.Empty,
                    entraOid = userOid,
                    competitorLicense = string.Empty,
                    marshalLicense = string.Empty,
                    flagCode = string.Empty
                });
            }

            var firstName = existingEntity.GetString("FirstName") ?? string.Empty;
            var surname = existingEntity.GetString("Surname") ?? string.Empty;
            var country = existingEntity.GetString("Country") ?? string.Empty;
            var region = existingEntity.GetString("Region") ?? string.Empty;
            var nickname = existingEntity.GetString("Nickname") ?? string.Empty;
            var nicknamePositionStr = existingEntity.GetString("NicknamePosition");
            NicknamePosition? nicknamePosition = null;
            if (nicknamePositionStr != null && Enum.TryParse<NicknamePosition>(nicknamePositionStr, out var parsedPosition))
                nicknamePosition = parsedPosition;
            var entraOid = existingEntity.GetString("EntraOid") ?? string.Empty;
            var competitorLicense = existingEntity.GetString("CompetitorLicense") ?? string.Empty;
            var marshalLicense = existingEntity.GetString("MarshalLicense") ?? string.Empty;
            var flagCode = FlagHelper.ParseFlagCode(country, region);
            var displayName = NameFormatter.FormatDisplayName(firstName, surname, nickname, nicknamePosition);

            return Ok(new
            {
                personRowKey = existingEntity.RowKey,
                firstName,
                surname,
                nickname,
                nicknamePosition = nicknamePosition?.ToString(),
                displayName,
                country,
                region,
                entraOid,
                competitorLicense,
                marshalLicense,
                flagCode
            });
        }

        /// <summary>
        /// Update the authenticated user's profile. Only allows updating own profile.
        /// </summary>
        [HttpPatch]
        public async Task<ActionResult> Patch([FromBody] UserProfileUpdateRequest request)
        {
            var userOid = GetUserOid();
            if (string.IsNullOrEmpty(userOid))
                return Unauthorized("Unable to determine user identity from token.");

            // Find the user's profile by EntraOid
            TableEntity? existingEntity = null;
            await foreach (var entity in _peopleClient.QueryAsync<TableEntity>(filter: $"EntraOid eq '{userOid}'", maxPerPage: 1))
            {
                existingEntity = entity;
                break;
            }

            if (existingEntity == null)
                return NotFound("Profile not found.");

            // Update allowed fields
            if (!string.IsNullOrEmpty(request.FirstName))
                existingEntity["FirstName"] = request.FirstName;
            if (!string.IsNullOrEmpty(request.Surname))
                existingEntity["Surname"] = request.Surname;
            if (request.Country != null)
                existingEntity["Country"] = request.Country;
            if (request.Region != null)
                existingEntity["Region"] = request.Region;
            if (!string.IsNullOrEmpty(request.Nickname))
                existingEntity["Nickname"] = request.Nickname;
            if (request.NicknamePosition != null)
                existingEntity["NicknamePosition"] = request.NicknamePosition?.ToString();

            // Recalculate FlagCode
            var country = existingEntity.GetString("Country") ?? string.Empty;
            var region = existingEntity.GetString("Region") ?? string.Empty;
            var flagCode = FlagHelper.ParseFlagCode(country, region);
            existingEntity["FlagCode"] = flagCode;

            await _peopleClient.UpdateEntityAsync(existingEntity, existingEntity.ETag, TableUpdateMode.Replace);

            var updatedNickname = existingEntity.GetString("Nickname") ?? string.Empty;
            var updatedNicknamePositionStr = existingEntity.GetString("NicknamePosition");
            NicknamePosition? updatedNicknamePosition = updatedNicknamePositionStr != null
                    ? Enum.TryParse<NicknamePosition>(updatedNicknamePositionStr, out var parsedPosition)
                        ? parsedPosition
                        : null
                    : null;

            return Ok(new
            {
                personRowKey = existingEntity.RowKey,
                firstName = existingEntity.GetString("FirstName") ?? string.Empty,
                surname = existingEntity.GetString("Surname") ?? string.Empty,
                nickname = updatedNickname,
                nicknamePosition = updatedNicknamePosition?.ToString(),
                displayName = NameFormatter.FormatDisplayName(
                    existingEntity.GetString("FirstName") ?? string.Empty,
                    existingEntity.GetString("Surname") ?? string.Empty,
                    updatedNickname, updatedNicknamePosition),
                country = existingEntity.GetString("Country") ?? string.Empty,
                region = existingEntity.GetString("Region") ?? string.Empty,
                entraOid = existingEntity.GetString("EntraOid") ?? string.Empty,
                competitorLicense = existingEntity.GetString("CompetitorLicense") ?? string.Empty,
                marshalLicense = existingEntity.GetString("MarshalLicense") ?? string.Empty,
                flagCode
            });
        }
    }

    public class UserProfileUpdateRequest
    {
        public string? FirstName { get; set; }
        public string? Surname { get; set; }
        public string? Nickname { get; set; }
        public NicknamePosition? NicknamePosition { get; set; }
        public string? Country { get; set; }
        public string? Region { get; set; }
    }
}
