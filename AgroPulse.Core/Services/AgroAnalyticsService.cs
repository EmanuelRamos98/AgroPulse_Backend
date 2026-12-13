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
        private async Task<double> GetEffectiveRainLast7DaysAsync(int lotId, DateOnly today)
        {
            var records = await _rainRepository.GetByLotIdAsync(lotId);
            var sevenDaysAgo = today.AddDays(-7);

            decimal total7d = records
                .Where(r => r.RecordDate >= sevenDaysAgo && r.RecordDate <= today)
                .GroupBy(r => r.RecordDate)
                .Select(g => g.OrderByDescending(r => r.Source).First()) // Prioriza Manual (2) sobre Satelital (1)
                .Sum(r => r.Millimeters);

            return (double)total7d;
        }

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
            var result = new List<FieldLotDto>();

            foreach (var lot in lots) 
            { 
                var forecast = await GetCachedForecastAsync(lot.Latitude, lot.Longitude);
                if (forecast is null)
                { 
                    result.Add(lot);
                    continue;
                }

                var upcomingHours = forecast.Hourly.Where(h => h.Time >= now.AddHours(-1)).ToList();
                var futureDaily = forecast.Daily.Where(d => d.Date >= today).Take(5).ToList();

                var currentHour = upcomingHours.FirstOrDefault();
                if (currentHour is not null)
                {
                    lot.CurrentSprayingStatus = EvaluateSprayingHour(currentHour).Status;
                }

                double recentRain7d = await GetEffectiveRainLast7DaysAsync(lot.Id, today);
                var soilAndWater = EvaluateSoilAndWaterBalance(lot, upcomingHours, futureDaily, recentRain7d);
                var alerts = GenerateAgroAlerts(lot, upcomingHours, soilAndWater, recentRain7d);

                lot.ActiveAlertsCount = alerts.Count;
                lot.MaxAlertSeverity = alerts.Any(a => a.Severity == "Critical")
                    ? "Critical"
                    : alerts.Any() ? "Warning" : null;

                result.Add(lot);
            }
            return result;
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

            // Calcular ventana de pulverización 48 horas
            var sprayingWindow = upcomingHours.Take(48).Select(EvaluateSprayingHour).ToList();

            // Obtener lluvia efectiva de los últimos 7 días (priorizando registros manuales)
            double recentRain7d = await GetEffectiveRainLast7DaysAsync(lot.Id, today);

            // Calcular el balance hídrico y estado del suelo
            var soilAndWater = EvaluateSoilAndWaterBalance(lot, upcomingHours, futureDaily, recentRain7d);

            // Generar alertas tempranas contextualizadas al cultivo y etapa
            var alerts = GenerateAgroAlerts(lot, upcomingHours, soilAndWater, recentRain7d);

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

        private static SoilAndWaterBalanceDto EvaluateSoilAndWaterBalance(FieldLotDto lot, List<HourlyWeatherDto> upcomingHours, List<DailyWeatherDto> daily, double effectiveRain7d)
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
            double netBalance = Math.Round(totalRain - totalEt0, 1);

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
                    else if (currentSoilMoisture < 0.15 && effectiveRain7d < 15.0)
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
                    // Solo hay déficit si el pronóstico 5d es negativo/suelo seco Y además llovió poco en los últimos 7 días
                    bool hasWaterDeficit = (currentSoilMoisture < 0.15 || netBalance < -15.0) && effectiveRain7d < 20.0;

                    if (currentSoilMoisture > 0.38)
                    {
                        isOptimal = false;
                        advice = $"Piso blando por exceso hídrico ({Math.Round(currentSoilMoisture * 100)}%): precaución con ingreso de pulverizadora o fertilizadora.";
                    }
                    else if (hasWaterDeficit)
                    {
                        isOptimal = false;
                        advice = isCriticalStage
                            ? $"Déficit hídrico en etapa crítica (humedad {Math.Round(currentSoilMoisture * 100)}%, balance pronosticado {netBalance} mm): alto impacto potencial en rinde."
                            : $"Reserva hídrica ajustada (humedad {Math.Round(currentSoilMoisture * 100)}%, balance pronosticado {netBalance} mm): monitorear evolución.";
                    }
                    else
                    {
                        isOptimal = true;
                        advice = effectiveRain7d >= 20.0
                            ? $"Buena recarga hídrica reciente ({effectiveRain7d:F1} mm en 7 días) y piso firme ({Math.Round(currentSoilMoisture * 100)}% humedad)."
                            : $"Piso firme para labores terrestres y reserva hídrica adecuada ({Math.Round(currentSoilMoisture * 100)}% humedad).";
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

        private static List<AgroAlertDto> GenerateAgroAlerts(FieldLotDto lot, List<HourlyWeatherDto> upcomingHours, SoilAndWaterBalanceDto soilAndWater, double effectiveRain7d)
        {
            var alerts = new List<AgroAlertDto>();

            // 1. Alerta de Helada Agronómica (solo si hay cultivo implantado: CropType != 0 y etapa > Pre-Siembra)
            var frostHour = upcomingHours.Take(72).FirstOrDefault(h => h.Temperature <= 3.0);
            if (frostHour is not null && lot.CropType != 0 && lot.CropStage > 0) 
            {
                alerts.Add(new AgroAlertDto
                {
                    Type = "HeladaAgronomica",
                    Title = "Riesgo de Helada Agronómica",
                    Severity = frostHour.Temperature <= 1.0 ? "Critical" : "Warning",
                    Message = $"Se prevén {frostHour.Temperature:F1}°C en abrigo el {frostHour.Time:dd/MM HH:mm} hs sobre {lot.CropTypeName}.",
                    TargetDate = frostHour.Time
                });
            }

            // 2. Alerta de Cama de Siembra (Pre-Siembra o Siembra con suelo frío, seco o saturado)
            if (lot.CropStage is 0 or 1 && !soilAndWater.IsSoilReadyForSowing)
            {
                alerts.Add(new AgroAlertDto
                {
                    Type = "SueloFrioSiembra",
                    Title = "Cama de Siembra No Óptima",
                    Severity = "Warning",
                    Message = soilAndWater.SoilAdvice
                });
            }

            // 3. Alerta de Estrés Hídrico en Floración o Llenado de Grano (Stages 3 y 4)
            if (lot.CropStage is 3 or 4 && soilAndWater.NetWaterBalanceMm < -15.0 && effectiveRain7d < 20.0)
            {
                alerts.Add(new AgroAlertDto
                {
                    Type = "EstresHidrico",
                    Title = "Déficit Hídrico en Etapa Crítica",
                    Severity = "Critical",
                    Message = $"Balance hídrico proyectado de {soilAndWater.NetWaterBalanceMm:F1} mm en {lot.CropStageName} de {lot.CropTypeName}."
                });
            }

            // Alerta de lluvia en Cosecha (Stage = 5)
            if (lot.CropStage == 5 && soilAndWater.Next5DaysRainMm > 10.0)
            {
                alerts.Add(new AgroAlertDto
                {
                    Type = "RiesgoCosecha",
                    Title = "Riesgo de Lluvia en Cosecha",
                    Severity = "Warning",
                    Message = $"Se pronostican {soilAndWater.Next5DaysRainMm} mm en los próximos 5 días con el lote listo para cosechar."
                });
            }

            // 5. Alerta de Ráfagas Intensas (vuelco/desgrane en cultivos implantados)
            var strongWindHour = upcomingHours.Take(72).FirstOrDefault(h => h.WindGusts >= 55);
            if (strongWindHour is not null && lot.CropType != 0 && lot.CropStage >= 3)
            {
                alerts.Add(new AgroAlertDto
                {
                    Type = "RafagasIntensas",
                    Title  = "Riesgo de Vuelco / Desgrane por Viento",
                    Severity = strongWindHour.WindGusts >= 70 ? "Critical" : "Warning",
                    Message = $"Ráfagas estimadas de {strongWindHour.WindGusts:F0} km/h el {strongWindHour.Time:dd/MM HH:mm} hs.",
                    TargetDate = strongWindHour.Time
                });
            }

            return alerts;
        }
    }
}
