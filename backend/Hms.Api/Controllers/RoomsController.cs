using Hms.Api.Caching;
using System.Data;
using Hms.Api.Contracts;
using Hms.Api.Data;
using Hms.Api.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Hms.Api.Controllers;

[ApiController, Authorize]
[Route("api/v1/properties/{hotelId:guid}")]
public sealed class RoomsController(HotelDatabase database, TenantAccess access, DirectoryCache cache) : ControllerBase
{
    [HttpGet("rooms")]
    public async Task<IActionResult> List(Guid hotelId, string? search)
    {
        if (!await access.Allows(User, hotelId, "Administrator", "Manager", "FrontDesk", "Housekeeping", "Supervisor"))
            return Forbid();
        var rooms = await cache.ReadAsync(DirectoryRegion.Rooms(hotelId), () => database.Rooms.AsNoTracking()
            .Where(row => row.HotelId == hotelId && !row.Archived).OrderBy(row => row.Number).ToListAsync());
        var term = search?.Trim();
        return Ok(string.IsNullOrEmpty(term) ? rooms : rooms.Where(room =>
            $"{room.Number} {room.Type}".Contains(term, StringComparison.OrdinalIgnoreCase)).ToList());
    }

    [HttpPost("rooms")]
    [AuditAction("added a room", "add a room")]
    public async Task<IActionResult> Add(Guid hotelId, RoomInput input)
    {
        if (!await access.Allows(User, hotelId, "Manager", "Administrator")) return Forbid();
        var room = new Room(hotelId, Guid.NewGuid(), input.Number.Trim(), input.Type.Trim(), input.Capacity, input.Rate, OutOfService: input.OutOfService, Description: NormalizeDescription(input.Description));
        database.Rooms.Add(room);
        try { await database.SaveChangesAsync(); }
        catch (DbUpdateException) { return Conflict("Room number is already in use."); }
        cache.Invalidate(DirectoryRegion.Rooms(hotelId));
        return Ok(room);
    }

    /// <summary>Closes or reopens a room without invalidating a current or future booking.</summary>
    [HttpPut("rooms/{roomId:guid}")]
    [AuditAction("updated a room", "update a room")]
    public async Task<IActionResult> Edit(Guid hotelId, Guid roomId, RoomInput input)
    {
        if (!await access.Allows(User, hotelId, "Manager", "Administrator")) return Forbid();
        await using var transaction = await database.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        if (input.OutOfService && await HasBookings(hotelId, roomId)) return Conflict("Resolve current and future bookings first.");
        var description = NormalizeDescription(input.Description);
        int updated;
        try
        {
            updated = await database.Rooms.Where(row => row.HotelId == hotelId && row.Id == roomId && !row.Archived)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.Number, input.Number.Trim())
                    .SetProperty(row => row.Type, input.Type.Trim()).SetProperty(row => row.Capacity, input.Capacity)
                    .SetProperty(row => row.Rate, input.Rate).SetProperty(row => row.OutOfService, input.OutOfService)
                    .SetProperty(row => row.Description, description));
        }
        catch (Microsoft.Data.SqlClient.SqlException exception) when (exception.Number is 1205 or 2601 or 2627)
        {
            return Conflict("The room or room number changed concurrently.");
        }
        await transaction.CommitAsync();
        if (updated == 0) return NotFound();
        cache.Invalidate(DirectoryRegion.Rooms(hotelId));
        return NoContent();
    }

    [HttpDelete("rooms/{roomId:guid}")]
    [AuditAction("removed a room", "remove a room")]
    public async Task<IActionResult> Remove(Guid hotelId, Guid roomId)
    {
        if (!await access.Allows(User, hotelId, "Manager", "Administrator")) return Forbid();
        await using var transaction = await database.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        var room = await database.Rooms.FindAsync(hotelId, roomId);
        if (room is null) return NotFound();
        if (await HasBookings(hotelId, roomId)) return Conflict("Resolve current and future bookings first.");
        if (await database.Reservations.AnyAsync(row => row.HotelId == hotelId && row.RoomId == roomId)
            || await database.Maintenance.AnyAsync(row => row.HotelId == hotelId && row.RoomId == roomId))
            database.Entry(room).CurrentValues.SetValues(room with { Archived = true });
        else database.Rooms.Remove(room);
        try { await database.SaveChangesAsync(); }
        catch (DbUpdateException) { return Conflict("The room changed concurrently."); }
        await transaction.CommitAsync();
        cache.Invalidate(DirectoryRegion.Rooms(hotelId));
        return NoContent();
    }

    [HttpPatch("rooms/{roomId:guid}/housekeeping")]
    [AuditAction("updated housekeeping status", "update housekeeping status")]
    public async Task<IActionResult> Housekeeping(Guid hotelId, Guid roomId, StatusInput input)
    {
        if (!await access.Allows(User, hotelId, "Housekeeping", "Supervisor", "Manager", "Administrator")) return Forbid();
        if (input.Status is not ("Dirty" or "Clean" or "Inspected")) return BadRequest();
        if (input.Status == "Inspected" && !await access.Allows(User, hotelId, "Supervisor", "Manager", "Administrator"))
            return Forbid();
        var updated = await database.Rooms.Where(row => row.HotelId == hotelId && row.Id == roomId && !row.Archived)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.Status, input.Status));
        if (updated == 0) return NotFound();
        cache.Invalidate(DirectoryRegion.Rooms(hotelId));
        return NoContent();
    }

    private Task<bool> CanManageMaintenance(Guid hotelId) =>
        access.Allows(User, hotelId, "Housekeeping", "Supervisor", "Manager", "Administrator");

    [HttpGet("maintenance")]
    public async Task<IActionResult> Maintenance(Guid hotelId)
    {
        if (!await CanManageMaintenance(hotelId)) return Forbid();
        var history = from issue in database.Maintenance
                      where issue.HotelId == hotelId
                      join room in database.Rooms on new { issue.HotelId, Id = issue.RoomId } equals new { room.HotelId, room.Id }
                      orderby issue.Resolved, issue.ReportedUtc descending, issue.Id
                      select new
                      {
                          issue.Id, issue.HotelId, issue.RoomId, RoomNumber = room.Number, issue.Description,
                          issue.Resolved, issue.ReportedUtc, issue.FixedUtc
                      };
        return Ok(await history.ToListAsync());
    }

    [HttpPost("maintenance")]
    [AuditAction("reported a maintenance issue", "report a maintenance issue")]
    public async Task<IActionResult> ReportIssue(Guid hotelId, MaintenanceInput input)
    {
        if (!await CanManageMaintenance(hotelId)) return Forbid();
        if (!await database.Rooms.AnyAsync(row => row.HotelId == hotelId && row.Id == input.RoomId && !row.Archived)) return NotFound();
        var issue = new MaintenanceIssue(hotelId, Guid.NewGuid(), input.RoomId, input.Description.Trim(), ReportedUtc: DateTime.UtcNow);
        database.Maintenance.Add(issue);
        await database.SaveChangesAsync();
        return Ok(issue);
    }

    /// <summary>Marks an issue fixed once, preserving its original fix time on retries.</summary>
    [HttpPatch("maintenance/{issueId:guid}/resolve")]
    [AuditAction("marked a maintenance issue fixed", "mark a maintenance issue fixed")]
    public async Task<IActionResult> ResolveIssue(Guid hotelId, Guid issueId)
    {
        if (!await CanManageMaintenance(hotelId)) return Forbid();
        var issues = database.Maintenance.Where(row => row.HotelId == hotelId && row.Id == issueId);
        var fixedUtc = DateTime.UtcNow;
        var updated = await issues.Where(row => !row.Resolved).ExecuteUpdateAsync(set =>
            set.SetProperty(row => row.Resolved, true).SetProperty(row => row.FixedUtc, fixedUtc));
        return updated > 0 || await issues.AnyAsync() ? NoContent() : NotFound();
    }

    private static string? NormalizeDescription(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private Task<bool> HasBookings(Guid hotelId, Guid roomId)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        return database.Reservations.AnyAsync(row => row.HotelId == hotelId && row.RoomId == roomId &&
            (row.Status == "CheckedIn" || (row.Status == "Confirmed" && row.Departure >= today)));
    }
}
