using LiveChartsCore;
using LiveChartsCore.Kernel;
using LiveChartsCore.SkiaSharpView;
using LiveChartsCore.SkiaSharpView.Painting;
using Microsoft.Win32;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using LiveChartsCore.Measure;

namespace TaipeiRoadWorkMonitor
{
    public partial class MainWindow : Window
    {
        private const string ApiUrl = "https://tpnco.blob.core.windows.net/blobfs/Todaywork.json";

        private static readonly HttpClient _httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(20)
        };

        private static readonly SKTypeface _chineseTypeface =
            SKFontManager.Default.MatchCharacter('漢') ?? SKTypeface.FromFamilyName("Microsoft JhengHei");

        private readonly List<RoadWorkItem> _allItems = new List<RoadWorkItem>();
        private readonly ObservableCollection<RoadWorkItem> _filteredItems = new ObservableCollection<RoadWorkItem>();

        private readonly List<LandmarkPoint> _landmarks = new List<LandmarkPoint>
        {
            new LandmarkPoint("台北車站", 25.0478, 121.5170),
            new LandmarkPoint("市政府 / 信義區", 25.0408, 121.5679),
            new LandmarkPoint("忠孝復興站", 25.0416, 121.5438),
            new LandmarkPoint("公館商圈", 25.0149, 121.5342),
            new LandmarkPoint("西門町商圈", 25.0421, 121.5074),
            new LandmarkPoint("捷運中山站", 25.0527, 121.5204)
        };

        private bool _isUpdatingFilters = false;
        private bool _nightFilterActive = false;
        private RoadWorkItem? _currentSelectedItem = null;

        private double _radarCenterLat = 25.0478;
        private double _radarCenterLon = 121.5170;
        private string _radarCenterName = "台北車站";

        public MainWindow()
        {
            // 使用新版 LiveCharts2 HasTextSettings 設定預設中文字型（消除過時警告）
            LiveCharts.Configure(config =>
                config.HasTextSettings(new TextSettings { DefaultTypeface = _chineseTypeface }));

            InitializeComponent();

            dgWorkList.ItemsSource = _filteredItems;
            InitializeDefaults();

            Loaded += async (s, e) => await LoadDataAsync();
        }

        private void InitializeDefaults()
        {
            _isUpdatingFilters = true;

            cboDistrict.ItemsSource = new List<string> { "全部行政區" };
            cboDistrict.SelectedIndex = 0;

            cboAppMode.ItemsSource = new List<string> { "全部類別" };
            cboAppMode.SelectedIndex = 0;

            cboLandmark.ItemsSource = _landmarks;
            cboLandmark.DisplayMemberPath = "Name";
            cboLandmark.SelectedIndex = 0;

            // 設定圓餅圖右側圖例為淺灰字體，在暗黑背景上更清楚
            CategoryPieChart.LegendTextPaint = new SolidColorPaint(new SKColor(229, 229, 229)) { SKTypeface = _chineseTypeface };

            _isUpdatingFilters = false;
        }

        private async void BtnRefresh_Click(object sender, RoutedEventArgs e)
        {
            await LoadDataAsync();
        }

        private async Task LoadDataAsync()
        {
            btnRefresh.IsEnabled = false;
            txtStatus.Text = "正在連線臺北市政府開放資料平台下載最新施工資訊...";

            try
            {
                string json = await _httpClient.GetStringAsync(ApiUrl);
                var parsedList = ParseTodayWorkJson(json);

                foreach (var old in _allItems)
                    old.PropertyChanged -= Item_PropertyChanged;

                _allItems.Clear();
                foreach (var item in parsedList)
                {
                    item.PropertyChanged += Item_PropertyChanged;
                    _allItems.Add(item);
                }

                PopulateFilterOptions();
                ApplyFilters();
                UpdateRadar();

                txtUpdateTime.Text = $"最後更新：{DateTime.Now:yyyy/MM/dd HH:mm:ss}";
                txtStatus.Text = $"載入成功！共 {_allItems.Count} 筆今日施工資訊（拖曳中間分隔線可自由縮放版面）。";
            }
            catch (Exception ex)
            {
                txtStatus.Text = "載入失敗，請檢查網路連線。";
                MessageBox.Show($"無法讀取臺北市今日施工資訊：\n{ex.Message}",
                    "連線錯誤", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                btnRefresh.IsEnabled = true;
            }
        }

        private List<RoadWorkItem> ParseTodayWorkJson(string json)
        {
            var list = new List<RoadWorkItem>();
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;

            IEnumerable<JsonElement> elements = Enumerable.Empty<JsonElement>();
            bool isGeoJson = false;

            if (root.ValueKind == JsonValueKind.Array)
            {
                elements = root.EnumerateArray();
            }
            else if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("features", out JsonElement features) && features.ValueKind == JsonValueKind.Array)
                {
                    elements = features.EnumerateArray();
                    isGeoJson = true;
                }
                else if (root.TryGetProperty("result", out JsonElement resultObj) &&
                         resultObj.TryGetProperty("results", out JsonElement resultsArr) &&
                         resultsArr.ValueKind == JsonValueKind.Array)
                {
                    elements = resultsArr.EnumerateArray();
                }
                else if (root.TryGetProperty("results", out JsonElement directResults) && directResults.ValueKind == JsonValueKind.Array)
                {
                    elements = directResults.EnumerateArray();
                }
                else if (root.TryGetProperty("data", out JsonElement dataArr) && dataArr.ValueKind == JsonValueKind.Array)
                {
                    elements = dataArr.EnumerateArray();
                }
            }

            foreach (JsonElement el in elements)
            {
                JsonElement props = el;
                double? geoLon = null;
                double? geoLat = null;

                if (isGeoJson)
                {
                    if (el.TryGetProperty("properties", out JsonElement p))
                        props = p;

                    if (el.TryGetProperty("geometry", out JsonElement geom) &&
                        geom.ValueKind == JsonValueKind.Object &&
                        geom.TryGetProperty("coordinates", out JsonElement coords) &&
                        coords.ValueKind == JsonValueKind.Array)
                    {
                        var coordList = coords.EnumerateArray().ToList();
                        if (coordList.Count >= 2 &&
                            coordList[0].ValueKind == JsonValueKind.Number &&
                            coordList[1].ValueKind == JsonValueKind.Number)
                        {
                            geoLon = coordList[0].GetDouble();
                            geoLat = coordList[1].GetDouble();
                        }
                    }
                }

                string appModeCode = GetString(props, "AppMode");
                double rawX = GetDouble(props, "X");
                double rawY = GetDouble(props, "Y");

                (double lat, double lon) = ConvertToWgs84(rawX, rawY);
                if ((lat == 0 || lon == 0) && geoLat.HasValue && geoLon.HasValue)
                {
                    (lat, lon) = ConvertToWgs84(geoLon.Value, geoLat.Value);
                }

                string isBlockRaw = GetString(props, "IsBlock");

                var item = new RoadWorkItem
                {
                    Ac_no = GetString(props, "Ac_no"),
                    Sno = GetString(props, "sno"),
                    AppMode = appModeCode,
                    AppModeName = TranslateAppMode(appModeCode),
                    C_Name = string.IsNullOrWhiteSpace(GetString(props, "C_Name")) ? "未分類" : GetString(props, "C_Name"),
                    Addr = GetString(props, "Addr"),
                    App_Name = GetString(props, "App_Name"),
                    Co_Ti = GetString(props, "Co_Ti"),
                    Cb_Da = FormatMinguoDate(GetString(props, "Cb_Da")),
                    Ce_Da = FormatMinguoDate(GetString(props, "Ce_Da")),
                    NPurp = GetString(props, "NPurp"),
                    DLen = GetDouble(props, "DLen"),
                    IsStay = GetString(props, "IsStay"),
                    IsBlock = NormalizeYesNo(isBlockRaw),
                    IsBlockingTraffic = CheckIsBlocked(isBlockRaw),
                    PlanB = GetString(props, "PlanB"),
                    Tc_Ma = GetString(props, "Tc_Ma"),
                    Tc_Tl = GetString(props, "Tc_Tl"),
                    WItem = GetString(props, "WItem"),
                    RawX = rawX,
                    RawY = rawY,
                    Latitude = lat,
                    Longitude = lon
                };

                list.Add(item);
            }

            return list;
        }

        private static string GetString(JsonElement el, string propName)
        {
            if (el.ValueKind != JsonValueKind.Object) return string.Empty;

            foreach (JsonProperty p in el.EnumerateObject())
            {
                if (string.Equals(p.Name, propName, StringComparison.OrdinalIgnoreCase))
                {
                    return p.Value.ValueKind switch
                    {
                        JsonValueKind.String => p.Value.GetString()?.Trim() ?? string.Empty,
                        JsonValueKind.Number => p.Value.GetRawText(),
                        JsonValueKind.True => "true",
                        JsonValueKind.False => "false",
                        _ => string.Empty
                    };
                }
            }
            return string.Empty;
        }

        private static double GetDouble(JsonElement el, string propName)
        {
            string s = GetString(el, propName);
            if (double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out double val))
                return val;
            return 0;
        }

        private static string TranslateAppMode(string code)
        {
            return code.Trim().ToUpperInvariant() switch
            {
                "0" => "施工通報",
                "3" => "銑鋪通報",
                "4" => "搶修通報",
                "5" => "道路維護通報",
                "6" => "人手孔施工通報",
                "B" => "建案公設復舊",
                "" => "未分類",
                _ => $"其他 ({code})"
            };
        }

        private static string FormatMinguoDate(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "-";
            string digits = new string(raw.Where(char.IsDigit).ToArray());
            if (digits.Length == 7 &&
                int.TryParse(digits.Substring(0, 3), out int rocYear) &&
                int.TryParse(digits.Substring(3, 2), out int month) &&
                int.TryParse(digits.Substring(5, 2), out int day))
            {
                return $"{rocYear + 1911}/{month:D2}/{day:D2}";
            }
            return raw;
        }

        private static bool CheckIsBlocked(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return false;
            string v = raw.Trim().ToUpperInvariant();
            if (v == "N" || v == "0" || v == "FALSE" || v == "否" || v.Contains("無") || v.Contains("不影響"))
                return false;
            if (v == "Y" || v == "1" || v == "TRUE" || v == "是" || v.Contains("影響"))
                return true;
            return false;
        }

        private static string NormalizeYesNo(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "否";
            return CheckIsBlocked(raw) ? "是" : "否";
        }

        private static (double Lat, double Lon) ConvertToWgs84(double x, double y)
        {
            if (x == 0 || y == 0) return (0, 0);

            if (x >= 118 && x <= 124 && y >= 21 && y <= 27)
                return (y, x);

            const double a = 6378137.0;
            const double b = 6356752.314245;
            const double lon0 = 121.0 * Math.PI / 180.0;
            const double k0 = 0.9999;
            const double dx = 250000.0;
            const double dy = 0.0;

            double e = Math.Sqrt(1.0 - (b * b) / (a * a));
            double e2 = (e * e) / (1.0 - e * e);

            double xAdj = x - dx;
            double yAdj = y - dy;
            double m = yAdj / k0;

            double eSq = e * e;
            double mu = m / (a * (1.0 - eSq / 4.0 - 3.0 * Math.Pow(eSq, 2) / 64.0 - 5.0 * Math.Pow(eSq, 3) / 256.0));
            double e1 = (1.0 - Math.Sqrt(1.0 - eSq)) / (1.0 + Math.Sqrt(1.0 - eSq));

            double j1 = 3.0 * e1 / 2.0 - 27.0 * Math.Pow(e1, 3) / 32.0;
            double j2 = 21.0 * Math.Pow(e1, 2) / 16.0 - 55.0 * Math.Pow(e1, 4) / 32.0;
            double j3 = 151.0 * Math.Pow(e1, 3) / 96.0;
            double j4 = 1097.0 * Math.Pow(e1, 4) / 512.0;

            double fp = mu + j1 * Math.Sin(2.0 * mu) + j2 * Math.Sin(4.0 * mu)
                           + j3 * Math.Sin(6.0 * mu) + j4 * Math.Sin(8.0 * mu);

            double sinFp = Math.Sin(fp);
            double cosFp = Math.Cos(fp);
            double tanFp = Math.Tan(fp);

            double c1 = e2 * cosFp * cosFp;
            double t1 = tanFp * tanFp;
            double r1 = a * (1.0 - eSq) / Math.Pow(1.0 - eSq * sinFp * sinFp, 1.5);
            double n1 = a / Math.Sqrt(1.0 - eSq * sinFp * sinFp);
            double d = xAdj / (n1 * k0);

            double q1 = n1 * tanFp / r1;
            double q2 = (d * d) / 2.0;
            double q3 = (5.0 + 3.0 * t1 + 10.0 * c1 - 4.0 * c1 * c1 - 9.0 * e2) * Math.Pow(d, 4) / 24.0;
            double q4 = (61.0 + 90.0 * t1 + 298.0 * c1 + 45.0 * t1 * t1 - 3.0 * c1 * c1 - 252.0 * e2) * Math.Pow(d, 6) / 720.0;
            double latRad = fp - q1 * (q2 - q3 + q4);

            double q5 = d;
            double q6 = (1.0 + 2.0 * t1 + c1) * Math.Pow(d, 3) / 6.0;
            double q7 = (5.0 - 2.0 * c1 + 28.0 * t1 - 3.0 * c1 * c1 + 8.0 * e2 + 24.0 * t1 * t1) * Math.Pow(d, 5) / 120.0;
            double lonRad = lon0 + (q5 - q6 + q7) / cosFp;

            return (latRad * 180.0 / Math.PI, lonRad * 180.0 / Math.PI);
        }

        private void PopulateFilterOptions()
        {
            _isUpdatingFilters = true;

            var districts = new List<string> { "全部行政區" };
            districts.AddRange(_allItems.Select(x => x.C_Name).Distinct().OrderBy(x => x));
            cboDistrict.ItemsSource = districts;
            cboDistrict.SelectedIndex = 0;

            var modes = new List<string> { "全部類別" };
            modes.AddRange(_allItems.Select(x => x.AppModeName).Distinct().OrderBy(x => x));
            cboAppMode.ItemsSource = modes;
            cboAppMode.SelectedIndex = 0;

            _isUpdatingFilters = false;
        }

        private void Filter_Changed(object sender, RoutedEventArgs e)
        {
            if (!_isUpdatingFilters)
                ApplyFilters();
        }

        private void TxtKeyword_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!_isUpdatingFilters)
                ApplyFilters();
        }

        private void BtnChipAll_Click(object sender, RoutedEventArgs e)
        {
            BtnClearFilter_Click(sender, e);
        }

        private void BtnChipEmergency_Click(object sender, RoutedEventArgs e)
        {
            _isUpdatingFilters = true;
            _nightFilterActive = false;
            chkOnlyBlock.IsChecked = false;
            cboDistrict.SelectedIndex = 0;

            var items = cboAppMode.ItemsSource as List<string>;
            if (items != null && items.Contains("搶修通報"))
                cboAppMode.SelectedItem = "搶修通報";
            else
                cboAppMode.SelectedIndex = 0;

            _isUpdatingFilters = false;
            ApplyFilters();
            txtStatus.Text = "已套用快篩：搶修通報。";
        }

        private void BtnChipBlock_Click(object sender, RoutedEventArgs e)
        {
            _isUpdatingFilters = true;
            _nightFilterActive = false;
            cboAppMode.SelectedIndex = 0;
            chkOnlyBlock.IsChecked = true;
            _isUpdatingFilters = false;
            ApplyFilters();
            txtStatus.Text = "已套用快篩：影響通行案件。";
        }

        private void BtnChipNight_Click(object sender, RoutedEventArgs e)
        {
            _nightFilterActive = true;
            ApplyFilters();
            txtStatus.Text = "已套用快篩：夜間時段施工。";
        }

        private void BtnClearFilter_Click(object sender, RoutedEventArgs e)
        {
            _isUpdatingFilters = true;
            _nightFilterActive = false;
            cboDistrict.SelectedIndex = 0;
            cboAppMode.SelectedIndex = 0;
            txtKeyword.Text = string.Empty;
            chkOnlyBlock.IsChecked = false;
            _isUpdatingFilters = false;

            ApplyFilters();
            txtStatus.Text = "已重置所有篩選條件。";
        }

        private void ApplyFilters()
        {
            string selectedDistrict = cboDistrict.SelectedItem as string ?? "全部行政區";
            string selectedMode = cboAppMode.SelectedItem as string ?? "全部類別";
            string keyword = txtKeyword.Text.Trim();
            bool onlyBlock = chkOnlyBlock.IsChecked == true;

            var query = _allItems.AsEnumerable();

            if (selectedDistrict != "全部行政區")
                query = query.Where(x => x.C_Name == selectedDistrict);

            if (selectedMode != "全部類別")
                query = query.Where(x => x.AppModeName == selectedMode);

            if (onlyBlock)
                query = query.Where(x => x.IsBlockingTraffic);

            if (_nightFilterActive)
            {
                query = query.Where(x =>
                    x.Co_Ti.Contains("夜") || x.Co_Ti.Contains("21") || x.Co_Ti.Contains("22") ||
                    x.Co_Ti.Contains("23") || x.Co_Ti.Contains("00") || x.Co_Ti.Contains("01") ||
                    x.Co_Ti.Contains("02") || x.Co_Ti.Contains("03") || x.Co_Ti.Contains("04") ||
                    x.Co_Ti.Contains("05"));
            }

            if (!string.IsNullOrEmpty(keyword))
            {
                query = query.Where(x =>
                    x.Addr.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                    x.App_Name.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                    x.NPurp.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                    x.Ac_no.Contains(keyword, StringComparison.OrdinalIgnoreCase));
            }

            _filteredItems.Clear();
            foreach (var item in query)
                _filteredItems.Add(item);

            UpdateKpiCards();
            UpdateCharts();
        }

        private void Item_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(RoadWorkItem.IsSelected))
                UpdateSelectedCount();
        }

        private void UpdateKpiCards()
        {
            txtTotalCount.Text = _filteredItems.Count.ToString("N0");
            txtBlockCount.Text = _filteredItems.Count(x => x.IsBlockingTraffic).ToString("N0");
            txtTotalLength.Text = _filteredItems.Sum(x => x.DLen).ToString("N1");
            UpdateSelectedCount();
        }

        private void UpdateSelectedCount()
        {
            txtSelectedCount.Text = _allItems.Count(x => x.IsSelected).ToString("N0");
        }

        private void UpdateCharts()
        {
            var districtGroups = _filteredItems
                .GroupBy(x => x.C_Name)
                .Select(g => new { District = g.Key, Count = g.Count() })
                .OrderByDescending(g => g.Count)
                .ToList();

            DistrictChart.Series = new ISeries[]
            {
                new ColumnSeries<int>
                {
                    Name = "施工案件數",
                    Values = districtGroups.Select(g => g.Count).ToArray(),
                    Fill = new SolidColorPaint(new SKColor(240, 78, 35)),
                    DataLabelsPaint = new SolidColorPaint(new SKColor(250, 250, 250)) { SKTypeface = _chineseTypeface },
                    DataLabelsSize = 12
                }
            };

            DistrictChart.XAxes = new Axis[]
            {
                new Axis
                {
                    Labels = districtGroups.Select(g => g.District).ToArray(),
                    LabelsRotation = 15,
                    TextSize = 12,
                    LabelsPaint = new SolidColorPaint(new SKColor(163, 163, 163)) { SKTypeface = _chineseTypeface }
                }
            };

            DistrictChart.YAxes = new Axis[]
            {
                new Axis
                {
                    MinLimit = 0,
                    MinStep = 1,
                    TextSize = 11,
                    LabelsPaint = new SolidColorPaint(new SKColor(115, 115, 115)) { SKTypeface = _chineseTypeface }
                }
            };

            var categoryGroups = _filteredItems
                .GroupBy(x => x.AppModeName)
                .Select(g => new { Category = g.Key, Count = g.Count() })
                .OrderByDescending(g => g.Count)
                .ToList();

            var meliusColors = new SKColor[]
            {
                new SKColor(240, 78, 35),
                new SKColor(251, 146, 60),
                new SKColor(82, 82, 91),
                new SKColor(194, 65, 12),
                new SKColor(115, 115, 115),
                new SKColor(63, 63, 70)
            };

            // ✅ 貼上這整段取代上面：
            double totalPieCount = Math.Max(1, categoryGroups.Sum(x => x.Count));

            var pieSeries = new List<ISeries>();
            for (int i = 0; i < categoryGroups.Count; i++)
            {
                var cat = categoryGroups[i];
                bool showLabel = (cat.Count / totalPieCount) >= 0.05;

                pieSeries.Add(new PieSeries<int>
                {
                    Name = cat.Category,
                    Values = new[] { cat.Count },
                    MaxRadialColumnWidth = 40, // 改成實心圓餅就換成 InnerRadius = 0
                    Fill = new SolidColorPaint(meliusColors[i % meliusColors.Length]),
                    DataLabelsPosition = PolarLabelsPosition.Middle,
                    DataLabelsPaint = showLabel
                        ? new SolidColorPaint(new SKColor(250, 250, 250)) { SKTypeface = _chineseTypeface }
                        : null,
                    DataLabelsSize = 13
                });
            }

            CategoryPieChart.Series = pieSeries;
        }

        private void CboLandmark_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!IsLoaded) return;
            if (cboLandmark.SelectedItem is LandmarkPoint lm)
            {
                _radarCenterLat = lm.Lat;
                _radarCenterLon = lm.Lon;
                _radarCenterName = lm.Name;
                UpdateRadar();
            }
        }

        private void BtnUseSelectedAsCenter_Click(object sender, RoutedEventArgs e)
        {
            if (_currentSelectedItem == null || _currentSelectedItem.Latitude == 0)
            {
                MessageBox.Show("請先在左側清單點選一筆有座標的施工點。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            _radarCenterLat = _currentSelectedItem.Latitude;
            _radarCenterLon = _currentSelectedItem.Longitude;
            _radarCenterName = _currentSelectedItem.Addr;
            UpdateRadar();
        }

        private void SldRadius_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!IsLoaded || txtRadiusLabel == null) return;
            txtRadiusLabel.Text = $"{(int)sldRadius.Value} 公尺";
            UpdateRadar();
        }

        private void UpdateRadar()
        {
            if (lstRadarResults == null || txtRadarSummary == null || sldRadius == null) return;

            double radiusMeters = sldRadius.Value;

            var nearby = _allItems
                .Where(x => x.Latitude != 0 && x.Longitude != 0)
                .Select(x => new
                {
                    Item = x,
                    Distance = CalculateDistanceMeters(_radarCenterLat, _radarCenterLon, x.Latitude, x.Longitude)
                })
                .Where(x => x.Distance <= radiusMeters)
                .OrderBy(x => x.Distance)
                .ToList();

            int blockCount = nearby.Count(x => x.Item.IsBlockingTraffic);

            txtRadarSummary.Text = $"中心【{_radarCenterName}】方圓 {radiusMeters:N0}m 內共 {nearby.Count} 處施工（影響通行 {blockCount} 處）";

            lstRadarResults.Items.Clear();
            foreach (var n in nearby)
            {
                string tag = n.Item.IsBlockingTraffic ? "[影響通行]" : "[一般施工]";
                lstRadarResults.Items.Add($"{n.Distance:N0}m ｜ {tag} {n.Item.C_Name} {n.Item.Addr} ({n.Item.AppModeName})");
            }

            if (nearby.Count == 0)
                lstRadarResults.Items.Add("此半徑範圍內目前無施工通報。");
        }

        private static double CalculateDistanceMeters(double lat1, double lon1, double lat2, double lon2)
        {
            const double R = 6371000;
            double dLat = (lat2 - lat1) * Math.PI / 180.0;
            double dLon = (lon2 - lon1) * Math.PI / 180.0;
            double a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
                       Math.Cos(lat1 * Math.PI / 180.0) * Math.Cos(lat2 * Math.PI / 180.0) *
                       Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
            double c = 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
            return R * c;
        }

        private void DgWorkList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            _currentSelectedItem = dgWorkList.SelectedItem as RoadWorkItem;

            if (_currentSelectedItem == null)
            {
                btnOpenMap.IsEnabled = false;
                btnCopyAlert.IsEnabled = false;
                return;
            }

            txtDetailAddr.Text = $"[{_currentSelectedItem.C_Name}] {_currentSelectedItem.Addr}";
            txtDetailUnit.Text = string.IsNullOrWhiteSpace(_currentSelectedItem.App_Name) ? "-" : _currentSelectedItem.App_Name;
            txtDetailPurpose.Text = string.IsNullOrWhiteSpace(_currentSelectedItem.NPurp) ? "-" : _currentSelectedItem.NPurp;
            txtDetailDate.Text = $"{_currentSelectedItem.Cb_Da} ~ {_currentSelectedItem.Ce_Da} ({_currentSelectedItem.Co_Ti})";

            string contact = string.IsNullOrWhiteSpace(_currentSelectedItem.Tc_Ma) ? "無資料" : _currentSelectedItem.Tc_Ma;
            string phone = string.IsNullOrWhiteSpace(_currentSelectedItem.Tc_Tl) ? "" : $" ({_currentSelectedItem.Tc_Tl})";
            txtDetailContact.Text = contact + phone;

            txtDetailPlanB.Text = string.IsNullOrWhiteSpace(_currentSelectedItem.PlanB)
                ? "官方未註記替代方案，請留意現場交維人員引導。"
                : _currentSelectedItem.PlanB;

            btnOpenMap.IsEnabled = true;
            btnCopyAlert.IsEnabled = true;
        }

        private void BtnCopyAlert_Click(object sender, RoutedEventArgs e)
        {
            if (_currentSelectedItem == null) return;

            string warn = _currentSelectedItem.IsBlockingTraffic ? "[影響通行]" : "[施工提醒]";
            string plan = string.IsNullOrWhiteSpace(_currentSelectedItem.PlanB)
                ? "請提早改道或依現場指揮通行"
                : _currentSelectedItem.PlanB;

            string msg = $"{warn} 今日 {_currentSelectedItem.C_Name}「{_currentSelectedItem.Addr}」有{_currentSelectedItem.AppModeName}（時段：{_currentSelectedItem.Co_Ti}）。替代方案：{plan}";

            Clipboard.SetText(msg);
            txtStatus.Text = "已將施工快訊複製到剪貼簿。";
        }

        private void BtnOpenMap_Click(object sender, RoutedEventArgs e)
        {
            if (_currentSelectedItem == null) return;

            string url;
            if (_currentSelectedItem.Latitude != 0 && _currentSelectedItem.Longitude != 0)
            {
                url = string.Format(CultureInfo.InvariantCulture,
                    "https://www.google.com/maps/search/?api=1&query={0:F6},{1:F6}",
                    _currentSelectedItem.Latitude, _currentSelectedItem.Longitude);
            }
            else
            {
                string addrQuery = Uri.EscapeDataString($"臺北市{_currentSelectedItem.C_Name}{_currentSelectedItem.Addr}");
                url = $"https://www.google.com/maps/search/?api=1&query={addrQuery}";
            }

            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }

        private void BtnSelectAll_Click(object sender, RoutedEventArgs e)
        {
            foreach (var item in _filteredItems)
                item.IsSelected = true;
            UpdateSelectedCount();
        }

        private void BtnUnselectAll_Click(object sender, RoutedEventArgs e)
        {
            foreach (var item in _filteredItems)
                item.IsSelected = false;
            UpdateSelectedCount();
        }

        private List<RoadWorkItem> GetSelectedItemsOrWarn()
        {
            var selected = _allItems.Where(x => x.IsSelected).ToList();
            if (selected.Count == 0)
            {
                MessageBox.Show("請先在左側表格勾選至少一筆「存檔」資料。\n（或點「全選目前清單」快速勾選）",
                    "尚未勾選資料", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            return selected;
        }

        private void BtnExportCsv_Click(object sender, RoutedEventArgs e)
        {
            var selected = GetSelectedItemsOrWarn();
            if (selected.Count == 0) return;

            var dlg = new SaveFileDialog
            {
                Filter = "CSV 檔案 (*.csv)|*.csv",
                FileName = $"臺北市施工清單_{DateTime.Now:yyyyMMdd_HHmm}.csv"
            };

            if (dlg.ShowDialog() != true) return;

            var sb = new StringBuilder();
            sb.AppendLine("核備文號,行政區,通報類別,施工位置,施工單位,施工起日,施工迄日,施工時段,影響通行,挖掘長度(m),挖掘目的,替代方案,監工,監工電話,緯度,經度");

            foreach (var item in selected)
            {
                sb.AppendLine(string.Join(",",
                    CsvEscape(item.Ac_no),
                    CsvEscape(item.C_Name),
                    CsvEscape(item.AppModeName),
                    CsvEscape(item.Addr),
                    CsvEscape(item.App_Name),
                    CsvEscape(item.Cb_Da),
                    CsvEscape(item.Ce_Da),
                    CsvEscape(item.Co_Ti),
                    CsvEscape(item.IsBlock),
                    item.DLen.ToString(CultureInfo.InvariantCulture),
                    CsvEscape(item.NPurp),
                    CsvEscape(item.PlanB),
                    CsvEscape(item.Tc_Ma),
                    CsvEscape(item.Tc_Tl),
                    item.Latitude.ToString("F6", CultureInfo.InvariantCulture),
                    item.Longitude.ToString("F6", CultureInfo.InvariantCulture)
                ));
            }

            File.WriteAllText(dlg.FileName, sb.ToString(), new UTF8Encoding(true));
            txtStatus.Text = $"已匯出 {selected.Count} 筆資料至 {dlg.FileName}";
            MessageBox.Show($"成功匯出 {selected.Count} 筆勾選資料！", "匯出完成", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private static string CsvEscape(string? val)
        {
            if (string.IsNullOrEmpty(val)) return "\"\"";
            string escaped = val.Replace("\"", "\"\"").Replace("\r", " ").Replace("\n", " ");
            return $"\"{escaped}\"";
        }

        private void BtnExportJson_Click(object sender, RoutedEventArgs e)
        {
            var selected = GetSelectedItemsOrWarn();
            if (selected.Count == 0) return;

            var dlg = new SaveFileDialog
            {
                Filter = "JSON 檔案 (*.json)|*.json",
                FileName = $"臺北市施工書籤_{DateTime.Now:yyyyMMdd_HHmm}.json"
            };

            if (dlg.ShowDialog() != true) return;

            var options = new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            };

            string jsonOut = JsonSerializer.Serialize(selected, options);
            File.WriteAllText(dlg.FileName, jsonOut, Encoding.UTF8);

            txtStatus.Text = $"已匯出 {selected.Count} 筆 JSON 至 {dlg.FileName}";
            MessageBox.Show($"成功匯出 {selected.Count} 筆 JSON 清單！", "匯出完成", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void BtnExportSummary_Click(object sender, RoutedEventArgs e)
        {
            var selected = GetSelectedItemsOrWarn();
            if (selected.Count == 0) return;

            var dlg = new SaveFileDialog
            {
                Filter = "文字報告 (*.txt)|*.txt",
                FileName = $"臺北市施工避雷簡報_{DateTime.Now:yyyyMMdd_HHmm}.txt"
            };

            if (dlg.ShowDialog() != true) return;

            var sb = new StringBuilder();
            sb.AppendLine("============================================================");
            sb.AppendLine("臺北市今日施工避雷簡報");
            sb.AppendLine($"產生時間：{DateTime.Now:yyyy/MM/dd HH:mm:ss}");
            sb.AppendLine($"關注路段數：{selected.Count} 處（其中影響通行：{selected.Count(x => x.IsBlockingTraffic)} 處）");
            sb.AppendLine("============================================================");
            sb.AppendLine();

            int idx = 1;
            foreach (var item in selected)
            {
                string warnTag = item.IsBlockingTraffic ? "[影響通行]" : "[一般施工]";
                sb.AppendLine($"{idx++}. {warnTag} {item.C_Name} — {item.Addr}");
                sb.AppendLine($"   類別：{item.AppModeName} ｜ 單位：{item.App_Name}");
                sb.AppendLine($"   日期：{item.Cb_Da} ~ {item.Ce_Da} ｜ 時段：{item.Co_Ti}");
                sb.AppendLine($"   目的：{item.NPurp}（長度約 {item.DLen} 公尺）");
                sb.AppendLine($"   改道建議：{(string.IsNullOrWhiteSpace(item.PlanB) ? "依現場交維指示通行" : item.PlanB)}");
                if (item.Latitude != 0 && item.Longitude != 0)
                {
                    sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                        "   地圖定位：https://www.google.com/maps/search/?api=1&query={0:F6},{1:F6}",
                        item.Latitude, item.Longitude));
                }
                sb.AppendLine();
            }

            File.WriteAllText(dlg.FileName, sb.ToString(), new UTF8Encoding(true));
            txtStatus.Text = $"已產生避雷簡報：{dlg.FileName}";
            MessageBox.Show($"已成功產生 {selected.Count} 筆路段的避雷簡報！", "匯出完成", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    public class LandmarkPoint
    {
        public string Name { get; set; }
        public double Lat { get; set; }
        public double Lon { get; set; }

        public LandmarkPoint(string name, double lat, double lon)
        {
            Name = name;
            Lat = lat;
            Lon = lon;
        }
    }

    public class RoadWorkItem : INotifyPropertyChanged
    {
        private bool _isSelected;

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected != value)
                {
                    _isSelected = value;
                    OnPropertyChanged();
                }
            }
        }

        public string Ac_no { get; set; } = string.Empty;
        public string Sno { get; set; } = string.Empty;
        public string AppMode { get; set; } = string.Empty;
        public string AppModeName { get; set; } = string.Empty;
        public string C_Name { get; set; } = string.Empty;
        public string Addr { get; set; } = string.Empty;
        public string App_Name { get; set; } = string.Empty;
        public string Co_Ti { get; set; } = string.Empty;
        public string Cb_Da { get; set; } = string.Empty;
        public string Ce_Da { get; set; } = string.Empty;
        public string NPurp { get; set; } = string.Empty;
        public double DLen { get; set; }
        public string IsStay { get; set; } = string.Empty;
        public string IsBlock { get; set; } = string.Empty;
        public bool IsBlockingTraffic { get; set; }
        public string PlanB { get; set; } = string.Empty;
        public string Tc_Ma { get; set; } = string.Empty;
        public string Tc_Tl { get; set; } = string.Empty;
        public string WItem { get; set; } = string.Empty;
        public double RawX { get; set; }
        public double RawY { get; set; }
        public double Latitude { get; set; }
        public double Longitude { get; set; }

        public event PropertyChangedEventHandler? PropertyChanged;

        protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }
}