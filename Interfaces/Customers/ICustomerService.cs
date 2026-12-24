using Sportive.API.DTOs;
using Sportive.API.Models;

namespace Sportive.API.Interfaces;

public interface ICustomerService
{
    Task<PaginatedResult<CustomerDetailDto>> GetCustomersAsync(
        int page, int pageSize, string? search = null,
        decimal? minSpent = null, int? minOrders = null,
        DateTime? joinStartDate = null, DateTime? joinEndDate = null,
        int? categoryId = null, bool? hasDebt = null,
        string? orderBy = null, bool isDescending = true,
        string? source = null,
        bool? hasLedgerActivity = null,
        bool? isActive = null,
        int? inactiveDays = null,
        bool? hasCredit = null);
    Task<List<CustomerLookupDto>> GetCustomerLookupAsync(string? search = null, bool? hasLedgerActivity = null);
    Task<List<int>> GetCustomerIdsByPhoneAsync(string phoneQuery);
    Task<List<int>> SearchCustomerIdsAsync(string query);
    Task<CustomerDetailDto?> GetCustomerByIdAsync(int id);
    Task<CustomerDetailDto?> GetCustomerByEmailAsync(string email);
    Task<CustomerDetailDto?> GetCustomerByUserIdAsync(string userId);
    Task<CustomerDetailDto> CreateCustomerAsync(CreateCustomerDto dto);
    Task<bool> ToggleCustomerAsync(int id);
    Task<bool> DeleteCustomerAsync(int id);
    Task<AddressDto> AddAddressAsync(int customerId, CreateAddressDto dto);
    Task<AddressDto> UpdateAddressAsync(int customerId, int addressId, UpdateAddressDto dto);
    Task DeleteAddressAsync(int customerId, int addressId);
    Task SetDefaultAddressAsync(int customerId, int addressId);
    Task EnsureCustomerAccountAsync(int customerId, bool isEmployee = false, int? employeeId = null);
    Task SyncAllMissingAccountsAsync();
    Task<CustomerDetailDto> UpdateCustomerAsync(int id, UpdateCustomerDto dto);
    Task<List<CustomerRfmDto>> GetRfmDataAsync(int? branchId = null, int? categoryId = null, OrderSource? source = null, DateTime? fromDate = null, DateTime? toDate = null);
    Task<int> GetOrCreateCustomerIdByUserIdAsync(string userId);
    Task EvaluateCustomerCategoryAsync(int customerId);
    Task<int> BulkUpdateCategoryAsync(List<int> customerIds, int categoryId);
    Task<CustomerInsightsDto> GetInsightsAsync();
    Task<CustomerTabCountsDto> GetTabCountsAsync(string? source = null);
}

public record CustomerTabCountsDto(int All, int Debtors, int Creditors, int Vip);
