namespace Hms.Api.Caching;

public readonly record struct DirectoryRegion(string Name, Guid? HotelId = null)
{
    public static DirectoryRegion PlatformProperties => new("platform-properties");
    public static DirectoryRegion PlatformUsers => new("platform-users");
    public static DirectoryRegion Rooms(Guid hotelId) => new("rooms", hotelId);
    public static DirectoryRegion Guests(Guid hotelId) => new("guests", hotelId);
    public static DirectoryRegion Staff(Guid hotelId) => new("staff", hotelId);
}
