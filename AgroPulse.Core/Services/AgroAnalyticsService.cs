using AgroPulse.Abstractions.DTOs.Analytics;
using AgroPulse.Abstractions.DTOs.Lost;
using AgroPulse.Abstractions.DTOs.Weather;
using AgroPulse.Abstractions.Interfaces;
using Microsoft.Extensions.Caching.Memory;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace AgroPulse.Core.Services
{
    public class AgroAnalyticsService(IFieldLotRepository _lotRepository, IWeatherService _weatherService, IRainRecordRepository _rainRepository, IMemoryCache _cache) : IAgroAnalyticsService
    {
        private async Task<AgroForecastDto?> GetCachedForecastAsync(decimal latitude, decimal longitude)
        {
            string cachedKey = $"forecast_{Math.Round(latitude, 2)}_{Math.Round(longitude, 2)}";

            if(_cache.TryGetValue(cachedKey, out AgroForecastDto? cachedForecast))
            {
                return cachedForecast;
            }

            var forecast = await _weatherService.GetAgroForecastAsync(latitude, longitude);
            if (forecast != null) 
            {
                _cache.Set(cachedKey, forecast, TimeSpan.FromMinutes(20));
            }
            return forecast;
        }

        public async Task<IEnumerable<FieldLotDto>> GetAllLotsSummaryAsync(int userId)
        {
            var lots = await _lotRepository.GetAllByUserIdAsync(userId);
            if(lots is null || !lots.Any()) return Enumerable.Empty<FieldLotDto>();

            var today = DateOnly.FromDateTime(DateTime.Today);
            var now = DateTime.Now;

            var summaryTasks = lots.Select(async lot =>
                {
                    var forecast = await GetCachedForecastAsync(lot.Latitude, lot.Longitude);
                    if (forecast is null) return lot;

                    var upcomingHours = forecast.Hourly.Where(h => h.Time >= now.AddHours(-1)).ToList();
                    var futureDaily = forecast.Daily.Where(d => d.Date >= today).Take(5).ToList();
                    
                    var currentHour = upcomingHours.FirstOrDefault();
                    if (currentHour is not null)
                    {
                        lot.CurrentSprayingStatus = EvaluateSprayingHour(currentHour).Status;
                    }

                    var soilAndWater = EvaluateSoilAndWaterBalance(lot, upcomingHours, futureDaily);
                    var alerts = GenerateAgroAlerts(lot, upcomingHours, soilAndWater);

                    lot.ActiveAlertsCount = alerts.Count;
                    lot.MaxAlertSeverity = alerts.Any(a => a.Severity == "Critical")
                        ? "Critical"
                        : alerts.Any() ? "Warning" : null;

                    return lot;
                }
            );
            return await Task.WhenAll(summaryTasks);
        }


        public async Task<LotDashboardDto?> GetLotDashboardDtoAsync(int lotId, int userId)
        {
            var lot = await _lotRepository.GetByIdAsync(lotId, userId);
            if(lot is null) return null;

            var forecast = await GetCachedForecastAsync(lot.Latitude, lot.Longitude);
            if (forecast is null)
            {
                return new LotDashboardDto { Lot = lot };
            }

            var today = DateOnly.FromDateTime(DateTime.Today);
            //Guardamos automaticamente lluvias en dias pasados siempre que sean > 0.2 mm
            var pastRainDays = forecast.Daily
                    .Where(d => d.Date < today && d.PrecipitationSum > 0.2)
                    .ToList();

            foreach (var day in pastRainDays)
            {
                await _rainRepository.SyncSatellitalRecordAsync(lot.Id, day.Date, (decimal)day.PrecipitationSum);
            }

            var now = DateTime.Now;
            var upcomingHours = forecast.Hourly.Where(h => h.Time >= now.AddHours(-1)).ToList();
            var futureDaily = forecast.Daily.Where(d => d.Date >= today).Take(5).ToList(); 
            var currentHour = upcomingHours.FirstOrDefault() ?? forecast.Hourly.FirstOrDefault();

            //Calcular ventana de pulverizacion 48 horas
            var sprayingWindow = upcomingHours.Take(48).Select(EvaluateSprayingHour).ToList();

            //Calcular el balance hidrico y estado del suelo
            var soilAndWater = EvaluateSoilAndWaterBalance(lot, upcomingHours, futureDaily);

            //Generar alertas tempranas contextualizadas al cultivo y etapa
            var alerts = GenerateAgroAlerts(lot, upcomingHours, soilAndWater);

            return new LotDashboardDto
            {
                Lot = lot,
                CurrentWeather = currentHour,
                SoilAndWater = soilAndWater,
                ActiveAlerts = alerts,
                SprayingWindow48h = sprayingWindow,
                DailyForecast = futureDaily
            };
        }

        private static SprayingHourDto EvaluateSprayingHour(HourlyWeatherDto hour)
        {
            double deltaT = CalculateDeltaT(hour.Temperature, hour.RelativeHumidity);
            string status, color, reason;

            // Reglas estrictas de pulverización
            if (hour.PrecipitationProbability > 40 || hour.Precipitation > 0.2)
            {
                status = "NoApto";
                color = "red";
                reason = "Alto riesgo de lavado por lluvia.";
            }
            else if (hour.WindSpeed > 15 || hour.WindGusts > 22)
            {
                status = "NoApto";
                color = "red";
                reason = $"Viento excesivo ({hour.WindSpeed} km/h, ráfagas {hour.WindGusts} km/h): riesgo de deriva.";
            }
            else if (deltaT > 10.0)
            {
                status = "NoApto";
                color = "red";
                reason = $"Delta T muy alto ({deltaT:F1}): evaporación rápida de la gota.";
            }
            else if (deltaT < 2.0)
            {
                status = "NoApto";
                color = "red";
                reason = $"Delta T muy bajo ({deltaT:F1}): riesgo de inversión térmica (nube flotante).";
            }
            // Reglas de precaución
            else if (hour.WindSpeed >= 10 || deltaT >= 8.0)
            {
                status = "Precaucion";
                color = "yellow";
                reason = deltaT >= 8.0
                    ? $"Delta T en límite ({deltaT:F1}): usar coadyuvante antievaporante."
                    : $"Viento moderado ({hour.WindSpeed} km/h): usar pastillas antideriva.";
            }
            else
            {
                status = "Apto";
                color = "green";
                reason = $"Condiciones óptimas (Delta T: {deltaT:F1}, Viento: {hour.WindSpeed} km/h).";
            }

            return new SprayingHourDto
            {
                Time = hour.Time,
                Temperature = hour.Temperature,
                RelativeHumidity = hour.RelativeHumidity,
                WindSpeed = hour.WindSpeed,
                WindGusts = hour.WindGusts,
                PrecipitationProbability = hour.PrecipitationProbability,
                DeltaT = Math.Round(deltaT, 1),
                Status = status,
                Color = color,
                Reason = reason
            };
        }

        /// IMPORTANTE
        /// Calcula el Delta T = Temperatura bulbo seco - Temperatura bulbo húmedo (Fórmula de Stull, 2011)
        
        private static double CalculateDeltaT(double tempC, int rh)
        {
            double wetBulb = tempC * Math.Atan(0.151977 * Math.Sqrt(rh + 8.313659))
                       + Math.Atan(tempC + rh)
                       - Math.Atan(rh - 1.676331)
                       + 0.00391838 * Math.Pow(rh, 1.5) * Math.Atan(0.023101 * rh)
                       - 4.686035;

            return Math.Max(0, tempC - wetBulb);
        }

        private static SoilAndWaterBalanceDto EvaluateSoilAndWaterBalance(FieldLotDto lot, List<HourlyWeatherDto> upcomingHours, List<DailyWeatherDto> daily)
        {
            var current = upcomingHours.FirstOrDefault();
            double currentSoilTemp = current?.SoilTemperature6cm ?? 0;
            double currentSoilMoisture = current?.SoilMoisture3To9cm ?? 0;

            // Promedio de temperatura del suelo a 6cm en las próximas 72hs
            double avgSoilTemp72h = upcomingHours.Take(72).Any()
                ? upcomingHours.Take(72).Average(h => h.SoilTemperature6cm)
                : currentSoilTemp;

            double totalRain = daily.Sum(d => d.PrecipitationSum);
            double totalEt0 = daily.Sum(d => d.Evapotranspiration);
            double netBalance = Math.Round(totalRain - totalEt0);

            bool isOptimal;
            string advice;

            switch (lot.CropStage)
            {
                // 0 = Pre-Siembra, 1 = Siembra -> Cama de siembra (temperatura + humedad)
                case 0:
                case 1:
                    bool isSummerCrop = lot.CropType is 1 or 2 or 4; // Soja, Maíz, Girasol
                    double minRequiredTemp = isSummerCrop ? 14.5 : 8.0;

                    if (currentSoilMoisture > 0.36)
                    {
                        isOptimal = false;
                        advice = $"Suelo saturado ({Math.Round(currentSoilMoisture * 100)}%): esperar oreo antes de sembrar para evitar compactación.";
                    }
                    else if (avgSoilTemp72h < minRequiredTemp)
                    {
                        isOptimal = false;
                        advice = $"Suelo frío ({avgSoilTemp72h:F1}°C prom. 72hs): esperar a superar {minRequiredTemp}°C para evitar fallas de emergencia.";
                    }
                    else if (currentSoilMoisture < 0.15)
                    {
                        isOptimal = false;
                        advice = $"Cama de siembra seca ({Math.Round(currentSoilMoisture * 100)}% humedad): evaluar profundidad o esperar lluvia.";
                    }
                    else
                    {
                        isOptimal = true;
                        advice = $"Cama de siembra óptima (Temp. prom. 72hs: {avgSoilTemp72h:F1}°C, humedad adecuada).";
                    }
                    break;
                // 2 = Vegetativo, 3 = Floración Crítica, 4 = Llenado de Grano -> Transitabilidad + reserva hídrica
                case 2:
                case 3:
                case 4:
                    bool isCriticalStage = lot.CropStage is 3 or 4;
                    if (currentSoilMoisture > 0.38)
                    {
                        isOptimal = false;
                        advice = $"Piso blando por exceso hídrico ({Math.Round(currentSoilMoisture * 100)}%): precaución con ingreso de pulverizadora o fertilizadora.";
                    }
                    else if (currentSoilMoisture < 0.15 || netBalance < -15.0)
                    {
                        isOptimal = false;
                        advice = isCriticalStage
                            ? $"Déficit hídrico en etapa crítica (humedad {Math.Round(currentSoilMoisture * 100)}%, balance {netBalance} mm): alto impacto potencial en rinde."
                            : $"Reserva hídrica ajustada (humedad {Math.Round(currentSoilMoisture * 100)}%, balance {netBalance} mm): monitorear evolución.";
                    }
                    else
                    {
                        isOptimal = true;
                        advice = $"Piso firme para labores terrestres y reserva hídrica adecuada ({Math.Round(currentSoilMoisture * 100)}% humedad).";
                    }
                    break;
                // 5 = Cosecha -> Piso firme para cosechadora y tolvas
                case 5:
                    if (currentSoilMoisture > 0.36)
                    {
                        isOptimal = false;
                        advice = $"Piso anegado ({Math.Round(currentSoilMoisture * 100)}% humedad): alto riesgo de huella y encajamiento de cosechadora/tolvas.";
                    }
                    else if (currentSoilMoisture > 0.28 || totalRain > 15.0)
                    {
                        isOptimal = false;
                        advice = $"Piso húmedo ({Math.Round(currentSoilMoisture * 100)}%): circular con precaución y tolvas a media carga.";
                    }
                    else
                    {
                        isOptimal = true;
                        advice = $"Piso firme y seco ({Math.Round(currentSoilMoisture * 100)}% humedad): condiciones óptimas para trilla y tránsito pesado.";
                    }
                    break;
                
                default:
                    isOptimal = true;
                    advice = $"Temperatura de suelo: {currentSoilTemp:F1}°C | Humedad: {Math.Round(currentSoilMoisture * 100)}%.";
                    break;
            }

            return new SoilAndWaterBalanceDto
            {
                CurrentSoilTemp6cm = Math.Round(currentSoilTemp, 1),
                CurrentSoilMoisture = Math.Round(currentSoilMoisture * 100),
                IsSoilReadyForSowing = isOptimal,
                SoilAdvice = advice,
                Next5DaysRainMm = Math.Round(totalRain, 1),
                Next5DaysEvapotranspirationMm = Math.Round(totalEt0, 1),
                NetWaterBalanceMm = netBalance
            };
        }

        private static List<AgroAlertDto> GenerateAgroAlerts(FieldLotDto lot, List<HourlyWeatherDto> upcomingHours, SoilAndWaterBalanceDto soilAndWater)
        {
            var alerts = new List<AgroAlertDto>();

            // Alerta de Helada Agronómica (Temp aire <= 3.0°C en próximas 72hs)
            var frostHour = upcomingHours.Take(72).FirstOrDefault(h => h.Temperature <= 3.0);
            if (frostHour is not null && lot.CropType != 0) // Si no es Barbecho
            {
                alerts.Add(new AgroAlertDto
                {
                    Type = "HeladaAgronomica",
                    Severity = frostHour.Temperature <= 1.0 ? "Critical" : "Warning",
                    Message = $"Riesgo de helada agronómica ({frostHour.Temperature:F1}°C en abrigo) sobre {lot.CropTypeName}.",
                    TargetDate = frostHour.Time
                });
            }

            // Alerta de Suelo Frío si el lote está en Pre-Siembra o Siembra
            if (lot.CropStage is 0 or 1 && !soilAndWater.IsSoilReadyForSowing)
            {
                alerts.Add(new AgroAlertDto
                {
                    Type = "SueloFrioSiembra",
                    Severity = "Warning",
                    Message = soilAndWater.SoilAdvice
                });
            }

            // Alerta de estrés hídrico en Floración Crítica (Stage = 3)
            if (lot.CropStage == 3 && soilAndWater.NetWaterBalanceMm < -15.0)
            {
                alerts.Add(new AgroAlertDto
                {
                    Type = "EstresHidrico",
                    Severity = "Critical",
                    Message = $"Déficit hídrico proyectado ({soilAndWater.NetWaterBalanceMm} mm) en etapa crítica de {lot.CropTypeName}."
                });
            }

            // Alerta de lluvia en Cosecha (Stage = 5)
            if (lot.CropStage == 5 && soilAndWater.Next5DaysRainMm > 10.0)
            {
                alerts.Add(new AgroAlertDto
                {
                    Type = "RiesgoCosecha",
                    Severity = "Warning",
                    Message = $"Se pronostican {soilAndWater.Next5DaysRainMm} mm en los próximos 5 días con el lote listo para cosechar."
                });
            }

            return alerts;
        }
    }
}
