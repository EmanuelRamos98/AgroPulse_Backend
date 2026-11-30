using AgroPulse.Abstractions.DTOs.Analytics;
using AgroPulse.Abstractions.DTOs.Lost;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace AgroPulse.Abstractions.Interfaces
{
    public interface IAgroAnalyticsService
    {
        Task<IEnumerable<FieldLotDto>> GetAllLotsSummaryAsync(int userId);
        Task<LotDashboardDto?> GetLotDashboardDtoAsync(int lotId, int userId);
    }
}
