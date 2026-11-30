using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace AgroPulse.Abstractions.DTOs.Lost
{
    public class FieldLotDto
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public decimal Latitude { get; set; }
        public decimal Longitude { get; set; }
        public decimal Hectares { get; set; }
        public byte CropType { get; set; }
        public string CropTypeName { get; set; } = string.Empty; 
        public byte CropStage { get; set; }
        public string CropStageName { get; set; } = string.Empty; 
        public DateOnly? SowingDate { get; set; }

        public string? CurrentSprayingStatus { get; set; }
        public int ActiveAlertsCount { get; set; }
        public string? MaxAlertSeverity { get; set; }
    }
}
