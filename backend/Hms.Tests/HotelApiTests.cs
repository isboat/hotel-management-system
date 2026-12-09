using Hms.Api.Data;
using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.AspNetCore.Hosting;

namespace Hms.Tests;

public sealed class HotelApiTests
{
    [Fact]
    public async Task StaffCanBookAndRecordCashOnlyWithinTheirTenant()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            const string password = "Test-only-strong-password";
            using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Development");
                builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                    new Dictionary<string, string?>
                    {
                        ["Jwt:Key"] = Guid.NewGuid().ToString(),
                        ["ConnectionStrings:Local"] = $"Data Source={Path.Combine(directory.FullName, "test.db")};Pooling=False",
                        ["Bootstrap:Email"] = "platform@example.test",
                        ["Bootstrap:Password"] = password
                    }));
            });
            using var platform = factory.CreateClient();
            using var staff = factory.CreateClient();
            Assert.Equal(HttpStatusCode.Unauthorized, (await staff.GetAsync("/api/v1/auth/properties")).StatusCode);
            await SignIn(platform, "platform@example.test", password);
            Assert.Empty((await Read(await platform.GetAsync("/api/v1/platform/properties"))).EnumerateArray());
            const string adminSearch = "/api/v1/platform/users?search=admin%40example.test";
            Assert.Empty((await Read(await platform.GetAsync(adminSearch))).GetProperty("items").EnumerateArray());
            var hotel = await CreateHotel(platform, "Accra Lodge");
            var other = await CreateHotel(platform, "Kumasi Lodge");
            var detailsUpdate = new { name = "Accra Lodge", telephone = "+233 24 123 4567", description = "A small guest house", address = "12 High Street, Accra" };
            Assert.Equal(HttpStatusCode.NoContent, (await platform.PutAsJsonAsync($"/api/v1/platform/properties/{hotel}", detailsUpdate)).StatusCode);
            var tenants = await Read(await platform.GetAsync("/api/v1/platform/properties"));
            var updatedHotel = Assert.Single(tenants.EnumerateArray(), row => row.GetProperty("id").GetString() == hotel);
            Assert.Equal(detailsUpdate.telephone, updatedHotel.GetProperty("telephone").GetString());
            Assert.Equal(detailsUpdate.description, updatedHotel.GetProperty("description").GetString());
            Assert.Equal(detailsUpdate.address, updatedHotel.GetProperty("address").GetString());
            Assert.Equal(HttpStatusCode.OK, (await platform.PostAsJsonAsync($"/api/v1/platform/properties/{hotel}/administrator",
                new { email = "admin@example.test", name = "Property Admin", role = "Administrator", password })).StatusCode);
            Assert.Single((await Read(await platform.GetAsync(adminSearch))).GetProperty("items").EnumerateArray());
            Assert.Empty((await Read(await platform.GetAsync(adminSearch + "&offset=1"))).GetProperty("items").EnumerateArray());
            Assert.Single((await Read(await platform.GetAsync(adminSearch))).GetProperty("items").EnumerateArray());

            var session = await SignIn(staff, "admin@example.test", password);
            var refresh = new { refreshToken = session.GetProperty("refreshToken").GetString() };
            var rotated = await Read(await staff.PostAsJsonAsync("/api/v1/auth/refresh", refresh));
            Assert.NotEqual(refresh.refreshToken, rotated.GetProperty("refreshToken").GetString());
            Assert.Equal(HttpStatusCode.Unauthorized, (await staff.PostAsJsonAsync("/api/v1/auth/refresh", refresh)).StatusCode);
            var path = $"/api/v1/properties/{hotel}";
            Assert.Equal(HttpStatusCode.Forbidden, (await staff.PutAsJsonAsync($"/api/v1/platform/properties/{hotel}", detailsUpdate)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await staff.PutAsJsonAsync($"{path}/details", detailsUpdate)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await staff.PostAsJsonAsync("/api/v1/platform/properties", new { name = "Denied" })).StatusCode);
            Assert.Empty((await Read(await staff.GetAsync($"{path}/guests"))).EnumerateArray());
            Assert.Empty((await Read(await staff.GetAsync($"{path}/guests?search=Smith"))).EnumerateArray());
            var staffListUrl = $"{path}/staff";
            Assert.Single((await Read(await staff.GetAsync(staffListUrl))).EnumerateArray());
            var newStaff = await Read(await staff.PostAsJsonAsync(staffListUrl,
                new { email = "cache-test@example.test", name = "Cache Test", role = "FrontDesk", password }));
            Assert.Equal(2, (await Read(await staff.GetAsync(staffListUrl))).GetArrayLength());
            Assert.Equal(HttpStatusCode.NoContent, (await staff.DeleteAsync($"{staffListUrl}/{newStaff.GetProperty("id").GetGuid()}")).StatusCode);
            Assert.Single((await Read(await staff.GetAsync(staffListUrl))).EnumerateArray());
            var guest = await Read(await staff.PostAsJsonAsync($"{path}/guests", new { name = "Smith", idNumber = "  GHA-00123  " }));
            var guestId = guest.GetProperty("id").GetGuid();
            var details = await Read(await staff.GetAsync($"{path}/guests/{guestId}"));
            Assert.Equal("GHA-00123", details.GetProperty("idNumber").GetString());
            Assert.Single((await Read(await staff.GetAsync($"{path}/guests?search=Smith"))).EnumerateArray());
            Assert.Empty((await Read(await staff.GetAsync($"{path}/guests?search=No%20Match"))).EnumerateArray());
            Assert.Single((await Read(await staff.GetAsync($"{path}/guests?search=%20sMiTh%20"))).EnumerateArray());
            var directoryListing = await Read(await staff.GetAsync($"{path}/guests"));
            Assert.False(Assert.Single(directoryListing.EnumerateArray()).TryGetProperty("idNumber", out _));
            Assert.Equal(HttpStatusCode.NoContent, (await staff.PutAsJsonAsync($"{path}/guests/{guestId}",
                new { name = "Smith", idNumber = "000123" })).StatusCode);
            var updated = await Read(await staff.GetAsync($"{path}/guests/{guestId}"));
            Assert.Equal("000123", updated.GetProperty("idNumber").GetString());
            Assert.Equal(HttpStatusCode.Forbidden, (await staff.GetAsync($"/api/v1/properties/{other}/guests/{guestId}")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await staff.GetAsync($"/api/v1/properties/{other}/rooms")).StatusCode);
            var reportUrl = $"{path}/reports/occupancy?arrival=2026-12-03&departure=2026-12-04";
            var initialReport = await Read(await staff.GetAsync(reportUrl));
            Assert.Equal(0, initialReport.GetProperty("available").GetInt32());
            Assert.Equal(HttpStatusCode.Forbidden, (await staff.GetAsync(
                $"/api/v1/properties/{other}/reports/occupancy?arrival=2026-12-03&departure=2026-12-04")).StatusCode);
            Assert.Empty((await Read(await staff.GetAsync($"{path}/rooms"))).EnumerateArray());
            var room = await Read(await staff.PostAsJsonAsync($"{path}/rooms", new { number = "101", type = "Double", capacity = 2, rate = 35000, description = "  Garden view  " }));
            Assert.Equal("Garden view", room.GetProperty("description").GetString());
            var cachedReport = await Read(await staff.GetAsync(reportUrl));
            Assert.Equal(0, cachedReport.GetProperty("available").GetInt32());
            var nextDayReport = await Read(await staff.GetAsync(
                $"{path}/reports/occupancy?arrival=2026-12-04&departure=2026-12-05"));
            Assert.Equal(1, nextDayReport.GetProperty("available").GetInt32());
            var roomId = room.GetProperty("id").GetString();
            Assert.Empty((await Read(await staff.GetAsync($"{path}/rooms?search=No%20Match"))).EnumerateArray());
            var matchingRooms = await Read(await staff.GetAsync($"{path}/rooms?search=%20101%20dOuBlE%20"));
            Assert.Equal(roomId, Assert.Single(matchingRooms.EnumerateArray()).GetProperty("id").GetString());
            Assert.Single((await Read(await staff.GetAsync($"{path}/rooms"))).EnumerateArray());

            Assert.Equal(HttpStatusCode.NoContent, (await staff.PutAsJsonAsync($"{path}/rooms/{roomId}",
                new { number = "101", type = "Double", capacity = 2, rate = 35000, description = "Garden view and balcony" })).StatusCode);
            var rooms = await Read(await staff.GetAsync($"{path}/rooms"));
            Assert.Equal("Garden view and balcony", Assert.Single(rooms.EnumerateArray()).GetProperty("description").GetString());
            var issue = await Read(await staff.PostAsJsonAsync($"{path}/maintenance", new { roomId, description = "Bathroom leak" }));
            var issueId = issue.GetProperty("id").GetGuid();
            Assert.False(issue.GetProperty("resolved").GetBoolean());
            Assert.NotEqual(JsonValueKind.Null, issue.GetProperty("reportedUtc").ValueKind);
            Assert.Equal(HttpStatusCode.Forbidden, (await staff.PatchAsync($"/api/v1/properties/{other}/maintenance/{issueId}/resolve", null)).StatusCode);
            var resolveIssue = $"{path}/maintenance/{issueId}/resolve";
            Assert.Equal(HttpStatusCode.NoContent, (await staff.PatchAsync(resolveIssue, null)).StatusCode);
            var history = await Read(await staff.GetAsync($"{path}/maintenance"));
            var fixedIssue = Assert.Single(history.EnumerateArray());
            Assert.True(fixedIssue.GetProperty("resolved").GetBoolean());
            Assert.Equal("101", fixedIssue.GetProperty("roomNumber").GetString());
            var fixedUtc = fixedIssue.GetProperty("fixedUtc").GetDateTime();
            Assert.True(fixedUtc >= issue.GetProperty("reportedUtc").GetDateTime());
            Assert.Equal(HttpStatusCode.NoContent, (await staff.PatchAsync(resolveIssue, null)).StatusCode);
            history = await Read(await staff.GetAsync($"{path}/maintenance"));
            Assert.Equal(fixedUtc, Assert.Single(history.EnumerateArray()).GetProperty("fixedUtc").GetDateTime());
            var booking = new { roomId, guest = "Test guest", arrival = "2026-12-03", departure = "2026-12-04" };
            var results = await Task.WhenAll(
                staff.PostAsJsonAsync($"{path}/reservations", booking),
                staff.PostAsJsonAsync($"{path}/reservations", booking));
            Assert.Single(results, response => response.StatusCode == HttpStatusCode.Conflict);
            var stay = await Read(Assert.Single(results, response => response.IsSuccessStatusCode));
            var bookingGuestId = stay.GetProperty("guestId").GetGuid();
            var bookedGuests = await Read(await staff.GetAsync($"{path}/guests?search=Test%20guest"));
            Assert.Equal(bookingGuestId, Assert.Single(bookedGuests.EnumerateArray()).GetProperty("id").GetGuid());
            var guestStays = await Read(await staff.GetAsync($"{path}/guests/{bookingGuestId}/stays"));
            var guestStay = Assert.Single(guestStays.EnumerateArray());
            Assert.Equal(stay.GetProperty("id").GetGuid(), guestStay.GetProperty("id").GetGuid());
            Assert.Equal("101", guestStay.GetProperty("roomNumber").GetString());
            var folio = $"{path}/folios/{stay.GetProperty("id").GetString()}";
            var shift = await Read(await staff.PostAsJsonAsync($"{path}/cash-shifts", new { amount = 10000 }));
            var shifts = await Read(await staff.GetAsync($"{path}/cash-shifts"));
            var listedShift = Assert.Single(shifts.EnumerateArray());
            Assert.Equal("Property Admin", listedShift.GetProperty("cashierName").GetString());
            Assert.Equal("ADMIN@EXAMPLE.TEST", listedShift.GetProperty("cashierEmail").GetString());
            Assert.Equal(10000, listedShift.GetProperty("float").GetInt64());
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var database = scope.ServiceProvider.GetRequiredService<HotelDatabase>();
                var openedLater = DateTime.UtcNow.AddMinutes(1);
                database.CashShifts.AddRange(Enumerable.Range(0, 101).Select(index =>
                    new CashShift(Guid.Parse(hotel), Guid.NewGuid(), Guid.NewGuid(), openedLater.AddSeconds(index), 0,
                        ClosedUtc: openedLater.AddMinutes(5))));
                await database.SaveChangesAsync();
            }
            var shiftsWithHistory = await Read(await staff.GetAsync($"{path}/cash-shifts"));
            Assert.Equal(101, shiftsWithHistory.GetArrayLength());
            Assert.Equal(shift.GetProperty("id").GetGuid(), shiftsWithHistory[0].GetProperty("id").GetGuid());
            var cash = new { reference = "test-receipt", amount = 25000, tendered = 30000 };
            var receipt = await Read(await staff.PostAsJsonAsync($"{folio}/payments", cash));
            var retry = await Read(await staff.PostAsJsonAsync($"{folio}/payments", cash));
            Assert.Equal(receipt.GetProperty("id").GetString(), retry.GetProperty("id").GetString());
            Assert.Equal(10000, (await Read(await staff.GetAsync(folio))).GetProperty("balance").GetInt64());
            var refund = new { paymentId = receipt.GetProperty("id").GetString(), reference = "test-refund", amount = 5000, reason = "Test refund" };
            await Read(await staff.PostAsJsonAsync($"{folio}/refunds", refund));
            var closed = await Read(await staff.PostAsJsonAsync($"{path}/cash-shifts/{shift.GetProperty("id").GetString()}/close", new { amount = 30000 }));
            Assert.Equal(30000, closed.GetProperty("expected").GetInt64());
            // Seed an active stay hidden behind 250 later arrivals.
            var hotelId = Guid.Parse(hotel);
            var activeRoomId = Guid.NewGuid();
            var activeStayId = Guid.NewGuid();
            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            var yesterday = today.AddDays(-1);
            var tomorrow = today.AddDays(1);
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var database = scope.ServiceProvider.GetRequiredService<HotelDatabase>();
                database.Rooms.Add(new Room(hotelId, activeRoomId, "102", "Double", 2, 0, "Clean"));
                database.Reservations.Add(new Reservation(hotelId, activeStayId, activeRoomId, "Long Stay", yesterday, tomorrow, 0, "CheckedIn"));
                database.Reservations.AddRange(Enumerable.Range(0, 250).Select(day =>
                    new Reservation(hotelId, Guid.NewGuid(), activeRoomId, "Future Guest", tomorrow.AddDays(day), tomorrow.AddDays(day + 1), 0)));
                database.RoomNights.AddRange(new RoomNight(hotelId, activeRoomId, yesterday, activeStayId),
                    new RoomNight(hotelId, activeRoomId, today, activeStayId));
                await database.SaveChangesAsync();
            }
            var firstPage = await Read(await staff.GetAsync($"{path}/reservations"));
            Assert.Equal(250, firstPage.GetArrayLength());
            Assert.DoesNotContain(firstPage.EnumerateArray(), row => row.GetProperty("id").GetGuid() == activeStayId);
            var filtered = await Read(await staff.GetAsync($"{path}/reservations?status=CheckedIn&search=long%20stay"));
            Assert.Equal(activeStayId, Assert.Single(filtered.EnumerateArray()).GetProperty("id").GetGuid());
            var overview = await Read(await staff.GetAsync($"{path}/reservations?status=CheckedIn&departure={tomorrow:yyyy-MM-dd}"));
            Assert.Equal(activeStayId, Assert.Single(overview.EnumerateArray()).GetProperty("id").GetGuid());
            Assert.Equal(HttpStatusCode.NoContent, (await staff.PatchAsJsonAsync($"{path}/reservations/{activeStayId}", new { status = "CheckedOut" })).StatusCode);
            var availability = await Read(await staff.GetAsync($"{path}/availability?arrival={today:yyyy-MM-dd}&departure={tomorrow:yyyy-MM-dd}"));
            Assert.Contains(availability.EnumerateArray(), row => row.GetProperty("id").GetGuid() == activeRoomId);
            var priorNight = await Read(await staff.GetAsync($"{path}/availability?arrival={yesterday:yyyy-MM-dd}&departure={today:yyyy-MM-dd}"));
            Assert.DoesNotContain(priorNight.EnumerateArray(), row => row.GetProperty("id").GetGuid() == activeRoomId);
            await Read(await staff.PostAsJsonAsync($"{path}/reservations", new { roomId = activeRoomId, guest = "Replacement Guest", arrival = today, departure = tomorrow }));
            var swagger = await Read(await staff.GetAsync("/swagger/v1/swagger.json"));
            Assert.Equal("Hotel Management API", swagger.GetProperty("info").GetProperty("title").GetString());
            var audit = (await Read(await staff.GetAsync($"{path}/audit?pageSize=100"))).GetProperty("items");
            var firstAuditPage = await Read(await staff.GetAsync($"{path}/audit?pageSize=1"));
            Assert.True(firstAuditPage.GetProperty("hasMore").GetBoolean());
            var snapshot = Uri.EscapeDataString(firstAuditPage.GetProperty("snapshotUtc").GetString()!);
            var secondAuditPage = await Read(await staff.GetAsync($"{path}/audit?pageSize=1&offset=1&snapshot={snapshot}"));
            Assert.NotEqual(firstAuditPage.GetProperty("items")[0].GetProperty("id").GetGuid(),
                secondAuditPage.GetProperty("items")[0].GetProperty("id").GetGuid());
            var matchingAudit = await Read(await staff.GetAsync($"{path}/audit?search=assigned%20guest%20%28test%20guest%29&result=success&pageSize=1"));
            Assert.Single(matchingAudit.GetProperty("items").EnumerateArray());
            Assert.False(matchingAudit.GetProperty("hasMore").GetBoolean());
            var platformAudit = await Read(await platform.GetAsync("/api/v1/platform/audit?search=platform%40example.test&pageSize=1"));
            Assert.Single(platformAudit.GetProperty("items").EnumerateArray());
            Assert.Contains(audit.EnumerateArray(), row => row.GetProperty("outcome").GetInt32() == 409);
            Assert.DoesNotContain("GHA-00123", audit.GetRawText());
            Assert.DoesNotContain("000123", audit.GetRawText());
            Assert.Contains(audit.EnumerateArray(), row => row.GetProperty("action").GetString() == "logged in" &&
                row.GetProperty("staffName").GetString() == "Property Admin");
            Assert.Contains(audit.EnumerateArray(), row => row.GetProperty("action").GetString() == "assigned guest (Test guest) to Room 101");
            Assert.Contains(audit.EnumerateArray(), row => row.GetProperty("action").GetString() == "viewed guest (Smith) details" &&
                row.GetProperty("staffName").GetString() == "Property Admin" &&
                row.GetProperty("staffEmail").GetString() == "ADMIN@EXAMPLE.TEST");
            Assert.Equal(HttpStatusCode.NoContent, (await platform.PatchAsJsonAsync($"/api/v1/platform/properties/{hotel}", new { status = "Suspended" })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await staff.GetAsync($"{path}/rooms")).StatusCode);
            const string newPassword = "A-strong-new-password";
            using var anonymous = factory.CreateClient();
            var change = new { currentPassword = password, newPassword };
            Assert.Equal(HttpStatusCode.Unauthorized,
                (await anonymous.PostAsJsonAsync("/api/v1/auth/change-password", change)).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await staff.PostAsJsonAsync("/api/v1/auth/change-password",
                new { currentPassword = "Incorrect password", newPassword })).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await staff.PostAsJsonAsync("/api/v1/auth/change-password",
                new { currentPassword = password, newPassword = "short" })).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent,
                (await staff.PostAsJsonAsync("/api/v1/auth/change-password", change)).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await staff.GetAsync("/api/v1/auth/properties")).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await staff.PostAsJsonAsync("/api/v1/auth/refresh",
                new { refreshToken = rotated.GetProperty("refreshToken").GetString() })).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync("/api/v1/auth/login",
                new { email = "admin@example.test", password })).StatusCode);
            await SignIn(staff, "admin@example.test", newPassword);

            var users = await Read(await platform.GetAsync("/api/v1/platform/users"));
            Assert.Contains(users.GetProperty("items").EnumerateArray(), row => row.GetProperty("isSystemAdmin").GetBoolean());
            var filteredUsers = await Read(await platform.GetAsync("/api/v1/platform/users?search=admin%40example.test"));
            var target = Assert.Single(filteredUsers.GetProperty("items").EnumerateArray());
            Assert.False(target.TryGetProperty("passwordHash", out _));
            var resetPath = $"/api/v1/platform/users/{target.GetProperty("id").GetGuid()}/reset";
            Assert.Equal(HttpStatusCode.Forbidden, (await staff.GetAsync("/api/v1/platform/users")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await staff.PostAsync(resetPath, null)).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsync(resetPath, null)).StatusCode);

            var code = (await Read(await platform.PostAsync(resetPath, null))).GetProperty("code").GetString();
            var recovery = new { code, password = "Recovered-strong-password" };
            Assert.Equal(HttpStatusCode.NoContent, (await anonymous.PostAsJsonAsync("/api/v1/auth/reset", recovery)).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await anonymous.PostAsJsonAsync("/api/v1/auth/reset", recovery)).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await staff.GetAsync("/api/v1/auth/properties")).StatusCode);
            await SignIn(staff, "admin@example.test", recovery.password);
            var recoveryAudit = await Read(await platform.GetAsync("/api/v1/platform/audit?search=issued%20a%20password%20reset%20code%20for"));
            var auditEntry = Assert.Single(recoveryAudit.GetProperty("items").EnumerateArray());
            Assert.Contains("Property Admin (admin@example.test)", auditEntry.GetProperty("action").GetString());
            Assert.DoesNotContain(code!, auditEntry.GetRawText());

            await Read(await platform.PostAsJsonAsync($"/api/v1/platform/properties/{other}/administrator",
                new { email = "admin@example.test", name = "Property Admin", role = "Administrator" }));
            var userPath = $"/api/v1/platform/users/{target.GetProperty("id").GetGuid()}";
            var accessPath = $"{userPath}/properties/{hotel}";
            Assert.Equal(HttpStatusCode.NoContent, (await platform.PatchAsJsonAsync(
                $"/api/v1/platform/properties/{hotel}", new { status = "Active" })).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await staff.GetAsync($"{path}/rooms")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await staff.DeleteAsync(accessPath)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await staff.DeleteAsync(userPath)).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await platform.DeleteAsync(accessPath)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await staff.GetAsync($"{path}/rooms")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await staff.GetAsync($"/api/v1/properties/{other}/rooms")).StatusCode);

            var remaining = await Read(await platform.GetAsync("/api/v1/platform/users?search=admin%40example.test"));
            var memberships = remaining.GetProperty("items")[0].GetProperty("hotels");
            Assert.Equal(other, Assert.Single(memberships.EnumerateArray()).GetProperty("id").GetString());
            var systemAdmin = Assert.Single(users.GetProperty("items").EnumerateArray(), row => row.GetProperty("isSystemAdmin").GetBoolean());
            Assert.Equal(HttpStatusCode.Conflict,
                (await platform.DeleteAsync($"/api/v1/platform/users/{systemAdmin.GetProperty("id").GetGuid()}")).StatusCode);
            var deleteCode = (await Read(await platform.PostAsync(resetPath, null))).GetProperty("code").GetString();
            Assert.Equal(HttpStatusCode.NoContent, (await platform.DeleteAsync(userPath)).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await staff.GetAsync("/api/v1/auth/properties")).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await anonymous.PostAsJsonAsync("/api/v1/auth/reset",
                new { code = deleteCode, password })).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync("/api/v1/auth/login",
                new { email = "admin@example.test", password = recovery.password })).StatusCode);


        }
        finally
        {
            Directory.Delete(directory.FullName, recursive: true);
        }
    }

    private static async Task<JsonElement> SignIn(HttpClient client, string email, string password)
    {
        var session = await Read(await client.PostAsJsonAsync("/api/v1/auth/login", new { email, password }));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.GetProperty("token").GetString());
        return session;
    }

    private static async Task<string> CreateHotel(HttpClient client, string name) =>
        (await Read(await client.PostAsJsonAsync("/api/v1/platform/properties", new { name }))).GetProperty("id").GetString()!;

    private static async Task<JsonElement> Read(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {body}");
        using var json = JsonDocument.Parse(body);
        return json.RootElement.Clone();
    }
}
