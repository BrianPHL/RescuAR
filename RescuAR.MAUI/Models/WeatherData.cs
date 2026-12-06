using System;
using System.Collections.Generic;

namespace RescuAR.App.Models
{
    public class HourlyForecastPoint
    {
        public string TimeLabel { get; set; } = string.Empty;
        public string ShortCondition { get; set; } = string.Empty;
        public double TemperatureCelsius { get; set; }
        public int WeatherCode { get; set; }
    }

    public class WeatherData
    {
        public string LocationName { get; set; } = string.Empty;
        public double TemperatureCelsius { get; set; }
        public double MaxTempCelsius { get; set; } = 31.0;
        public double MinTempCelsius { get; set; } = 24.0;
        public int WeatherCode { get; set; }
        public string ConditionDescription { get; set; } = string.Empty;
        public string ConditionSummary { get; set; } = string.Empty;
        public string IconPathData { get; set; } = string.Empty;
        public DateTime FetchedAt { get; set; } = DateTime.Now;
        public List<HourlyForecastPoint> HourlyForecast { get; set; } = new();
    }
}
