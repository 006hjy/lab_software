using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;

namespace task_manager
{
    public partial class MainWindow : Window
    {
        // ---- Win32 Beep API ----
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool Beep(uint dwFreq, uint dwDuration);

        // ---- Default pipe names ----
        private const string DefaultMfcPipe = "alicat_mfc";
        private const string DefaultChamberPipe = "chamber";
        private const string DefaultSelfPipe = "task_manager";

        /// <summary>Timeout for a single pipe request/response in ms.</summary>
        private const int PipeTimeoutMs = 5000;

        /// <summary>Poll interval used by wait-for-condition tasks, ms.</summary>
        private const int WaitPollMs = 1000;

        // ---- Task list ----
        private readonly List<TaskItem> _tasks = new List<TaskItem>();

        // ---- Pipe name snapshot (captured on the UI thread at Start, read by the runner thread) ----
        private string _runMfcPipe;
        private string _runChamberPipe;

        /// <summary>重复执行次数快照（Start 时从界面捕获）。</summary>
        private int _runRepeatCount = 1;

        /// <summary>Lock guarding writes to the log file.</summary>
        private static readonly object LogLock = new object();

        // ---- Execution state ----
        private Thread _runnerThread;
        private volatile bool _stopRequested;
        private volatile bool _running;

        /// <summary>暂停标志：仅对正在执行的 Wait seconds 任务生效。</summary>
        private volatile bool _paused;

        /// <summary>当前任务线程是否正处于 Wait seconds 的等待中（Pause 按钮可用条件）。</summary>
        private volatile bool _waitingActive;

        private volatile int _currentIndex = -1;
        private int _highlightedIndex = -1;
        private readonly object _statusLock = new object();

        /// <summary>窗口底部状态栏文字（get_status 的 Running 字段）。</summary>
        private volatile string _statusText = "";

        /// <summary>当前 MFC 管道名（实时跟随文本框）。</summary>
        private volatile string _mfcPipeName = DefaultMfcPipe;

        /// <summary>当前 chamber 管道名（实时跟随文本框）。</summary>
        private volatile string _chamberPipeName = DefaultChamberPipe;

        /// <summary>每秒轮询 chamber 得到的缓存快照（不可变对象，跨线程安全）。</summary>
        private volatile ChamberSnapshot _chamberSnapshot;

        /// <summary>每秒查询 chamber 状态的后台定时器。</summary>
        private Timer _chamberStatusTimer;

        /// <summary>Content of the last task that operated on the MFC.</summary>
        private volatile string _lastMfcTask;

        // ---- Self pipe server ----
        private Thread _pipeAcceptThread;
        private volatile bool _pipeRunning;

        // ---- Serialization ----
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();

        private static readonly Regex NumericRegex = new Regex(@"^-?\d*\.?\d{0,3}$");

        public MainWindow()
        {
            InitializeComponent();

            LoadConfig();
            BuildTypeCombo();
            RefreshTaskList();
            UpdateEditorVisibility();
            StartSelfPipeServer();

            // 每秒后台轮询 chamber 状态并缓存。
            _chamberStatusTimer = new Timer(OnChamberStatusTick, null, 0, 1000);
        }

        protected override void OnClosed(EventArgs e)
        {
            IniConfig.Write("Window", "Width", Width.ToString(CultureInfo.InvariantCulture));
            IniConfig.Write("Window", "Height", Height.ToString(CultureInfo.InvariantCulture));

            _chamberStatusTimer?.Dispose();
            _chamberStatusTimer = null;
            StopSelfPipeServer();
            _stopRequested = true;
            base.OnClosed(e);
        }

        // ================= Task list management =================

        /// <summary>Build the type combo with all task types.</summary>
        private void BuildTypeCombo()
        {
            TypeComboBox.Items.Clear();
            TypeComboBox.Items.Add(new TypeOption(TaskType.WaitSeconds, "Wait seconds"));
            TypeComboBox.Items.Add(new TypeOption(TaskType.MfcMix, "MFC: set mixing and apply"));
            TypeComboBox.Items.Add(new TypeOption(TaskType.MfcSetpoints, "MFC: set two flows"));
            TypeComboBox.Items.Add(new TypeOption(TaskType.ChamberSetTemp, "Chamber: set temperature"));
            TypeComboBox.Items.Add(new TypeOption(TaskType.ChamberSetHumidity, "Chamber: set humidity"));
            TypeComboBox.Items.Add(new TypeOption(TaskType.ChamberStart, "Chamber: start"));
            TypeComboBox.Items.Add(new TypeOption(TaskType.ChamberStop, "Chamber: stop"));
            TypeComboBox.Items.Add(new TypeOption(TaskType.ChamberWaitTemp, "Chamber: wait temperature"));
            TypeComboBox.Items.Add(new TypeOption(TaskType.ChamberWaitHumidity, "Chamber: wait humidity"));
            TypeComboBox.Items.Add(new TypeOption(TaskType.ChamberStartTempRamp, "Chamber: start temperature ramp"));
            TypeComboBox.Items.Add(new TypeOption(TaskType.ChamberStartHumRamp, "Chamber: start humidity ramp"));
            TypeComboBox.Items.Add(new TypeOption(TaskType.ChamberSetFan, "Chamber: set fan speed"));
            TypeComboBox.SelectedIndex = 0;
        }

        /// <summary>Description of a task, shown in the list.</summary>
        private static string Describe(TaskItem t)
        {
            string d = "";
            switch (t.Type)
            {
                case TaskType.WaitSeconds:
                    d = "Wait " + F(t.Seconds) + " s"
                        + (t.BeepSeconds > 0 ? " (beep last " + F(t.BeepSeconds) + " s)" : "");
                    break;
                case TaskType.MfcMix:
                    d = "MFC mix: total " + F(t.TotalFlow) + ", source " + F(t.SourceConc)
                        + ", target " + F(t.TargetConc);
                    break;
                case TaskType.MfcSetpoints:
                    d = "MFC flows: target " + F(t.TargetFlow) + ", background " + F(t.BackgroundFlow);
                    break;
                case TaskType.ChamberSetTemp:
                    d = "Chamber set temp " + F(t.Value) + " °C";
                    break;
                case TaskType.ChamberSetHumidity:
                    d = "Chamber set humidity " + F(t.Value) + " %RH";
                    break;
                case TaskType.ChamberStart:
                    d = "Chamber start";
                    break;
                case TaskType.ChamberStop:
                    d = "Chamber stop";
                    break;
                case TaskType.ChamberWaitTemp:
                    d = "Chamber wait temp " + F(t.Value) + " ± " + F(t.Tolerance) + " °C"
                        + (t.TimeoutSeconds > 0 ? " (timeout " + F(t.TimeoutSeconds) + " s)" : "");
                    break;
                case TaskType.ChamberWaitHumidity:
                    d = "Chamber wait humidity " + F(t.Value) + " ± " + F(t.Tolerance) + " %RH"
                        + (t.TimeoutSeconds > 0 ? " (timeout " + F(t.TimeoutSeconds) + " s)" : "");
                    break;
                case TaskType.ChamberStartTempRamp:
                    d = "Chamber temp ramp " + F(t.Value) + " → " + F(t.EndValue) + " °C over "
                        + F(t.DurationSeconds) + " s";
                    break;
                case TaskType.ChamberStartHumRamp:
                    d = "Chamber hum ramp " + F(t.Value) + " → " + F(t.EndValue) + " %RH over "
                        + F(t.DurationSeconds) + " s";
                    break;
                case TaskType.ChamberSetFan:
                    d = "Chamber set fan " + F(t.Value) + " %";
                    break;
            }
            return d;
        }

        private static string F(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

        private void RefreshTaskList()
        {
            TaskListBox.Items.Clear();
            foreach (TaskItem t in _tasks)
            {
                TaskListBox.Items.Add(new TaskListEntry(t, Describe(t)));
            }
            _highlightedIndex = -1;
            UpdateTaskHighlight();
            UpdateListButtons();
        }

        /// <summary>
        /// Highlight the task currently being executed in the task list.
        /// Safe to call from the runner thread; the UI update is dispatched.
        /// </summary>
        private void UpdateTaskHighlight()
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke((Action)UpdateTaskHighlight);
                return;
            }

            int current = _running ? _currentIndex : -1;
            for (int i = 0; i < TaskListBox.Items.Count; i++)
            {
                TaskListEntry entry = TaskListBox.Items[i] as TaskListEntry;
                if (entry != null)
                {
                    entry.IsCurrent = i == current;
                }
            }

            if (current >= 0 && current < TaskListBox.Items.Count && current != _highlightedIndex)
            {
                TaskListBox.ScrollIntoView(TaskListBox.Items[current]);
            }
            _highlightedIndex = current;
        }

        // ================= Task editor =================

        private void TypeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            UpdateEditorVisibility();
        }

        /// <summary>Show/hide editor fields based on the selected task type.</summary>
        private void UpdateEditorVisibility()
        {
            TypeOption opt = TypeComboBox.SelectedItem as TypeOption;
            TaskType type = opt != null ? opt.Type : TaskType.WaitSeconds;

            bool showSeconds = type == TaskType.WaitSeconds;
            bool showBeepSeconds = type == TaskType.WaitSeconds;

            bool showTotalFlow = type == TaskType.MfcMix;
            bool showSourceConc = type == TaskType.MfcMix;
            bool showTargetConc = type == TaskType.MfcMix;

            bool showTargetFlow = type == TaskType.MfcSetpoints;
            bool showBackgroundFlow = type == TaskType.MfcSetpoints;

            bool showValue = type == TaskType.ChamberSetTemp
                          || type == TaskType.ChamberSetHumidity
                          || type == TaskType.ChamberWaitTemp
                          || type == TaskType.ChamberWaitHumidity
                          || type == TaskType.ChamberStartTempRamp
                          || type == TaskType.ChamberStartHumRamp
                          || type == TaskType.ChamberSetFan;

            bool showEndValue = type == TaskType.ChamberStartTempRamp
                             || type == TaskType.ChamberStartHumRamp;

            bool showDuration = type == TaskType.ChamberStartTempRamp
                             || type == TaskType.ChamberStartHumRamp;

            bool showTolerance = type == TaskType.ChamberWaitTemp
                              || type == TaskType.ChamberWaitHumidity;

            bool showTimeout = type == TaskType.ChamberWaitTemp
                            || type == TaskType.ChamberWaitHumidity;

            SecondsLabel.Visibility = showSeconds ? Visibility.Visible : Visibility.Collapsed;
            SecondsTextBox.Visibility = showSeconds ? Visibility.Visible : Visibility.Collapsed;
            BeepSecondsLabel.Visibility = showBeepSeconds ? Visibility.Visible : Visibility.Collapsed;
            BeepSecondsTextBox.Visibility = showBeepSeconds ? Visibility.Visible : Visibility.Collapsed;

            TotalFlowLabel.Visibility = showTotalFlow ? Visibility.Visible : Visibility.Collapsed;
            TotalFlowTextBox.Visibility = showTotalFlow ? Visibility.Visible : Visibility.Collapsed;
            SourceConcLabel.Visibility = showSourceConc ? Visibility.Visible : Visibility.Collapsed;
            SourceConcTextBox.Visibility = showSourceConc ? Visibility.Visible : Visibility.Collapsed;
            TargetConcLabel.Visibility = showTargetConc ? Visibility.Visible : Visibility.Collapsed;
            TargetConcTextBox.Visibility = showTargetConc ? Visibility.Visible : Visibility.Collapsed;

            TargetFlowLabel.Visibility = showTargetFlow ? Visibility.Visible : Visibility.Collapsed;
            TargetFlowTextBox.Visibility = showTargetFlow ? Visibility.Visible : Visibility.Collapsed;
            BackgroundFlowLabel.Visibility = showBackgroundFlow ? Visibility.Visible : Visibility.Collapsed;
            BackgroundFlowTextBox.Visibility = showBackgroundFlow ? Visibility.Visible : Visibility.Collapsed;

            ValueLabel.Text = showEndValue ? "Start value:" : "Target value:";
            ValueLabel.Visibility = showValue ? Visibility.Visible : Visibility.Collapsed;
            ValueTextBox.Visibility = showValue ? Visibility.Visible : Visibility.Collapsed;

            EndValueLabel.Visibility = showEndValue ? Visibility.Visible : Visibility.Collapsed;
            EndValueTextBox.Visibility = showEndValue ? Visibility.Visible : Visibility.Collapsed;
            DurationLabel.Visibility = showDuration ? Visibility.Visible : Visibility.Collapsed;
            DurationTextBox.Visibility = showDuration ? Visibility.Visible : Visibility.Collapsed;

            ToleranceLabel.Visibility = showTolerance ? Visibility.Visible : Visibility.Collapsed;
            ToleranceTextBox.Visibility = showTolerance ? Visibility.Visible : Visibility.Collapsed;
            TimeoutLabel.Visibility = showTimeout ? Visibility.Visible : Visibility.Collapsed;
            TimeoutTextBox.Visibility = showTimeout ? Visibility.Visible : Visibility.Collapsed;
        }

        // ================= Editor buttons =================

        private void AddTaskButton_Click(object sender, RoutedEventArgs e)
        {
            // With multiple rows selected: append copies of the selected tasks to the end.
            var idxs = GetSelectedIndices();
            if (idxs.Count > 1)
            {
                var clones = idxs.Select(i => CloneTask(_tasks[i])).ToList();
                foreach (var c in clones)
                {
                    _tasks.Add(c);
                }
                SaveTasks();
                RefreshTaskList();
                SelectIndices(Enumerable.Range(_tasks.Count - clones.Count, clones.Count).ToList());
                return;
            }

            TaskItem t;
            if (!ReadEditor(out t))
            {
                return;
            }
            _tasks.Add(t);
            SaveTasks();
            RefreshTaskList();
        }

        private void EditTaskButton_Click(object sender, RoutedEventArgs e)
        {
            var selected = GetSelectedIndices();
            if (selected.Count != 1 || selected[0] >= _tasks.Count)
            {
                ShowError("Select exactly one task to edit.");
                return;
            }
            int idx = selected[0];
            TaskItem t;
            if (!ReadEditor(out t))
            {
                return;
            }
            _tasks[idx] = t;
            SaveTasks();
            RefreshTaskList();
            SelectIndices(new List<int> { idx });
        }

        private void DeleteTaskButton_Click(object sender, RoutedEventArgs e)
        {
            var idxs = GetSelectedIndices();
            if (idxs.Count == 0)
            {
                ShowError("Select task(s) to delete.");
                return;
            }
            for (int k = idxs.Count - 1; k >= 0; k--)
            {
                _tasks.RemoveAt(idxs[k]);
            }
            SaveTasks();
            RefreshTaskList();
            if (_tasks.Count > 0)
            {
                SelectIndices(new List<int> { Math.Min(idxs[0], _tasks.Count - 1) });
            }
        }

        private void DuplicateTaskButton_Click(object sender, RoutedEventArgs e)
        {
            var idxs = GetSelectedIndices();
            if (idxs.Count == 0)
            {
                ShowError("Select task(s) to copy.");
                return;
            }
            var clones = idxs.Select(i => CloneTask(_tasks[i])).ToList();
            int insertAt = idxs[idxs.Count - 1] + 1;
            for (int k = 0; k < clones.Count; k++)
            {
                _tasks.Insert(insertAt + k, clones[k]);
            }
            SaveTasks();
            RefreshTaskList();
            SelectIndices(Enumerable.Range(insertAt, clones.Count).ToList());
        }

        private void MoveUpButton_Click(object sender, RoutedEventArgs e)
        {
            MoveSelected(true);
        }

        private void MoveDownButton_Click(object sender, RoutedEventArgs e)
        {
            MoveSelected(false);
        }

        /// <summary>Move every selected task one step up/down; consecutive rows move as a block.</summary>
        private void MoveSelected(bool up)
        {
            var idxs = GetSelectedIndices();
            if (idxs.Count == 0)
            {
                return;
            }

            bool moved = false;
            if (up)
            {
                for (int k = 0; k < idxs.Count; k++)
                {
                    int i = idxs[k];
                    if (i == 0 || idxs.Contains(i - 1))
                    {
                        continue;
                    }
                    var tmp = _tasks[i - 1]; _tasks[i - 1] = _tasks[i]; _tasks[i] = tmp;
                    idxs[k] = i - 1;
                    moved = true;
                }
            }
            else
            {
                for (int k = idxs.Count - 1; k >= 0; k--)
                {
                    int i = idxs[k];
                    if (i >= _tasks.Count - 1 || idxs.Contains(i + 1))
                    {
                        continue;
                    }
                    var tmp = _tasks[i + 1]; _tasks[i + 1] = _tasks[i]; _tasks[i] = tmp;
                    idxs[k] = i + 1;
                    moved = true;
                }
            }

            if (!moved)
            {
                return;
            }
            SaveTasks();
            RefreshTaskList();
            SelectIndices(idxs);
        }

        private void UpdateListButtons()
        {
            int sel = TaskListBox.SelectedItems.Count;
            // Edit requires exactly one selection; multiple rows selected disables it.
            EditTaskButton.IsEnabled = sel == 1;
            bool hasSel = sel > 0;
            DeleteTaskButton.IsEnabled = hasSel;
            DuplicateTaskButton.IsEnabled = hasSel;
            MoveUpButton.IsEnabled = hasSel;
            MoveDownButton.IsEnabled = hasSel;
        }

        private void TaskListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            var idxs = GetSelectedIndices();
            if (idxs.Count == 1 && idxs[0] < _tasks.Count)
            {
                LoadEditor(_tasks[idxs[0]]);
            }
            UpdateListButtons();
        }

        /// <summary>Selected row indices, ascending.</summary>
        private List<int> GetSelectedIndices()
        {
            var idxs = new List<int>();
            foreach (var obj in TaskListBox.SelectedItems)
            {
                int i = TaskListBox.Items.IndexOf(obj);
                if (i >= 0)
                {
                    idxs.Add(i);
                }
            }
            idxs.Sort();
            return idxs;
        }

        /// <summary>Select the given rows after the list has been rebuilt.</summary>
        private void SelectIndices(List<int> idxs)
        {
            TaskListBox.UnselectAll();
            foreach (int i in idxs)
            {
                if (i >= 0 && i < TaskListBox.Items.Count)
                {
                    TaskListBox.SelectedItems.Add(TaskListBox.Items[i]);
                }
            }
        }

        private static TaskItem CloneTask(TaskItem src)
        {
            var t = new TaskItem
            {
                Type = src.Type,
                Seconds = src.Seconds,
                BeepSeconds = src.BeepSeconds,
                TotalFlow = src.TotalFlow,
                SourceConc = src.SourceConc,
                TargetConc = src.TargetConc,
                TargetFlow = src.TargetFlow,
                BackgroundFlow = src.BackgroundFlow,
                Value = src.Value,
                Tolerance = src.Tolerance,
                TimeoutSeconds = src.TimeoutSeconds,
                EndValue = src.EndValue,
                DurationSeconds = src.DurationSeconds
            };
            return t;
        }

        /// <summary>Load a task into the editor controls.</summary>
        private void LoadEditor(TaskItem t)
        {
            for (int i = 0; i < TypeComboBox.Items.Count; i++)
            {
                TypeOption opt = (TypeOption)TypeComboBox.Items[i];
                if (opt.Type == t.Type)
                {
                    TypeComboBox.SelectedIndex = i;
                    break;
                }
            }

            SecondsTextBox.Text = F(t.Seconds);
            BeepSecondsTextBox.Text = t.BeepSeconds > 0 ? F(t.BeepSeconds) : "";
            TotalFlowTextBox.Text = F(t.TotalFlow);
            SourceConcTextBox.Text = F(t.SourceConc);
            TargetConcTextBox.Text = F(t.TargetConc);
            TargetFlowTextBox.Text = F(t.TargetFlow);
            BackgroundFlowTextBox.Text = F(t.BackgroundFlow);
            ValueTextBox.Text = F(t.Value);
            ToleranceTextBox.Text = F(t.Tolerance);
            TimeoutTextBox.Text = t.TimeoutSeconds > 0 ? F(t.TimeoutSeconds) : "";
            EndValueTextBox.Text = F(t.EndValue);
            DurationTextBox.Text = t.DurationSeconds > 0 ? F(t.DurationSeconds) : "";
        }

        /// <summary>Read the editor controls into a new task. Shows an error and returns false if invalid.</summary>
        private bool ReadEditor(out TaskItem t)
        {
            t = new TaskItem();
            TypeOption opt = TypeComboBox.SelectedItem as TypeOption;
            TaskType type = opt != null ? opt.Type : TaskType.WaitSeconds;
            t.Type = type;

            double seconds, beepSeconds, totalFlow, sourceConc, targetConc;
            double targetFlow, backgroundFlow, value, tolerance, timeout;

            switch (type)
            {
                case TaskType.WaitSeconds:
                    if (!ReadDouble(SecondsTextBox, 0, 1e9, out seconds, "Seconds must be >= 0")) return false;
                    if (!ReadOptionalDouble(BeepSecondsTextBox, out beepSeconds, "Beep seconds must be a number")) return false;
                    if (beepSeconds > seconds)
                    {
                        ShowError("Beep seconds cannot exceed total seconds.");
                        return false;
                    }
                    t.Seconds = seconds;
                    t.BeepSeconds = beepSeconds;
                    break;

                case TaskType.MfcMix:
                    if (!ReadDouble(TotalFlowTextBox, 0.0001, 4000, out totalFlow, "Total flow must be > 0 and <= 4000 SCCM")) return false;
                    if (!ReadDouble(SourceConcTextBox, 0.0001, 1000000, out sourceConc, "Source conc must be > 0 and <= 1000000")) return false;
                    if (!ReadDouble(TargetConcTextBox, 0, 1000000, out targetConc, "Target conc must be >= 0 and <= 1000000")) return false;
                    if (targetConc > sourceConc)
                    {
                        ShowError("Target conc cannot exceed source conc.");
                        return false;
                    }
                    t.TotalFlow = totalFlow;
                    t.SourceConc = sourceConc;
                    t.TargetConc = targetConc;
                    break;

                case TaskType.MfcSetpoints:
                    if (!ReadDouble(TargetFlowTextBox, 0, 2000, out targetFlow, "Target flow must be between 0 and 2000 SCCM")) return false;
                    if (!ReadDouble(BackgroundFlowTextBox, 0, 2000, out backgroundFlow, "Background flow must be between 0 and 2000 SCCM")) return false;
                    t.TargetFlow = targetFlow;
                    t.BackgroundFlow = backgroundFlow;
                    break;

                case TaskType.ChamberSetTemp:
                    if (!ReadDouble(ValueTextBox, -40, 150, out value, "Temperature must be between -40 and 150 °C")) return false;
                    t.Value = value;
                    break;

                case TaskType.ChamberSetHumidity:
                    if (!ReadDouble(ValueTextBox, 0, 100, out value, "Humidity must be between 0 and 100 %RH")) return false;
                    t.Value = value;
                    break;

                case TaskType.ChamberWaitTemp:
                    if (!ReadDouble(ValueTextBox, -40, 150, out value, "Temperature must be between -40 and 150 °C")) return false;
                    if (!ReadDouble(ToleranceTextBox, 0, 100, out tolerance, "Tolerance must be >= 0")) return false;
                    if (!ReadOptionalDouble(TimeoutTextBox, out timeout, "Timeout must be a number")) return false;
                    t.Value = value;
                    t.Tolerance = tolerance;
                    t.TimeoutSeconds = timeout;
                    break;

                case TaskType.ChamberWaitHumidity:
                    if (!ReadDouble(ValueTextBox, 0, 100, out value, "Humidity must be between 0 and 100 %RH")) return false;
                    if (!ReadDouble(ToleranceTextBox, 0, 100, out tolerance, "Tolerance must be >= 0")) return false;
                    if (!ReadOptionalDouble(TimeoutTextBox, out timeout, "Timeout must be a number")) return false;
                    t.Value = value;
                    t.Tolerance = tolerance;
                    t.TimeoutSeconds = timeout;
                    break;

                case TaskType.ChamberStartTempRamp:
                    if (!ReadDouble(ValueTextBox, -40, 150, out value, "Temperature must be between -40 and 150 °C")) return false;
                    if (!ReadDouble(EndValueTextBox, -40, 150, out double endValue, "Temperature must be between -40 and 150 °C")) return false;
                    if (!ReadPositiveInt(DurationTextBox, out double duration, "Duration must be a positive integer (seconds)")) return false;
                    t.Value = value;
                    t.EndValue = endValue;
                    t.DurationSeconds = duration;
                    break;

                case TaskType.ChamberStartHumRamp:
                    if (!ReadDouble(ValueTextBox, 0, 100, out value, "Humidity must be between 0 and 100 %RH")) return false;
                    if (!ReadDouble(EndValueTextBox, 0, 100, out double endHum, "Humidity must be between 0 and 100 %RH")) return false;
                    if (!ReadPositiveInt(DurationTextBox, out double humDuration, "Duration must be a positive integer (seconds)")) return false;
                    t.Value = value;
                    t.EndValue = endHum;
                    t.DurationSeconds = humDuration;
                    break;

                case TaskType.ChamberSetFan:
                    if (!ReadDouble(ValueTextBox, 30, 100, out value, "Fan speed must be between 30 and 100 %")) return false;
                    t.Value = value;
                    break;
            }
            return true;
        }

        private static bool ReadDouble(TextBox tb, double min, double max, out double v, string error)
        {
            if (!double.TryParse(tb.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v) || v < min || v > max)
            {
                ShowError(error);
                return false;
            }
            return true;
        }

        /// <summary>Read an optional timeout (empty string = 0 = no timeout).</summary>
        private static bool ReadOptionalDouble(TextBox tb, out double v, string error)
        {
            v = 0;
            string s = tb.Text.Trim();
            if (string.IsNullOrEmpty(s)) return true;
            if (!double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v) || v < 0)
            {
                ShowError(error);
                return false;
            }
            return true;
        }

        /// <summary>Read a whole positive number (ramp duration in seconds).</summary>
        private static bool ReadPositiveInt(TextBox tb, out double v, string error)
        {
            v = 0;
            if (!double.TryParse(tb.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v)
                || v < 1 || v > 1e9 || Math.Abs(v - Math.Round(v)) > 0.0001)
            {
                ShowError(error);
                return false;
            }
            return true;
        }

        private static void ShowError(string msg)
        {
            MessageBox.Show(msg, "Task Manager", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        // ================= Numeric input validation =================

        private void NumericTextBox_PreviewTextInput(object sender, TextCompositionEventArgs e)
        {
            var tb = (TextBox)sender;
            string candidate = tb.Text
                .Remove(tb.SelectionStart, tb.SelectionLength)
                .Insert(tb.SelectionStart, e.Text);
            if (!NumericRegex.IsMatch(candidate))
            {
                e.Handled = true;
            }
        }

        private void NumericTextBox_Pasting(object sender, DataObjectPastingEventArgs e)
        {
            var tb = (TextBox)sender;
            if (e.DataObject.GetDataPresent(typeof(string)))
            {
                string pasted = (string)e.DataObject.GetData(typeof(string));
                string candidate = tb.Text
                    .Remove(tb.SelectionStart, tb.SelectionLength)
                    .Insert(tb.SelectionStart, pasted);
                if (!NumericRegex.IsMatch(candidate))
                {
                    e.CancelCommand();
                }
            }
            else
            {
                e.CancelCommand();
            }
        }

        // ================= Persistence =================

        private void LoadConfig()
        {
            // Window size
            double width, height;
            if (double.TryParse(IniConfig.Read("Window", "Width", ""), NumberStyles.Float, CultureInfo.InvariantCulture, out width) && width >= 400)
            {
                Width = width;
            }
            if (double.TryParse(IniConfig.Read("Window", "Height", ""), NumberStyles.Float, CultureInfo.InvariantCulture, out height) && height >= 300)
            {
                Height = height;
            }

            string mfc = IniConfig.Read("Pipes", "MfcPipe", DefaultMfcPipe);
            string chamber = IniConfig.Read("Pipes", "ChamberPipe", DefaultChamberPipe);
            string self = IniConfig.Read("Pipes", "SelfPipe", DefaultSelfPipe);
            if (!string.IsNullOrEmpty(mfc)) MfcPipeTextBox.Text = mfc;
            if (!string.IsNullOrEmpty(chamber)) ChamberPipeTextBox.Text = chamber;
            if (!string.IsNullOrEmpty(self)) SelfPipeTextBox.Text = self;
            _mfcPipeName = MfcPipeTextBox.Text.Trim();
            _chamberPipeName = ChamberPipeTextBox.Text.Trim();

            string repeat = IniConfig.Read("Run", "Repeat", "1");
            int repeatCount;
            if (int.TryParse(repeat, NumberStyles.Integer, CultureInfo.InvariantCulture, out repeatCount)
                && repeatCount >= 1)
            {
                RepeatEdit.Text = repeatCount.ToString(CultureInfo.InvariantCulture);
            }

            _tasks.Clear();
            _tasks.AddRange(TaskListCodec.Load());
        }

        /// <summary>MFC 管道名文本框变化 → 立即更新 <see cref="_mfcPipeName"/>。</summary>
        private void OnMfcPipeTextChanged(object sender, TextChangedEventArgs e)
        {
            _mfcPipeName = MfcPipeTextBox.Text.Trim();
        }

        /// <summary>Chamber 管道名文本框变化 → 立即更新 <see cref="_chamberPipeName"/>。</summary>
        private void OnChamberPipeTextChanged(object sender, TextChangedEventArgs e)
        {
            _chamberPipeName = ChamberPipeTextBox.Text.Trim();
        }

        private void SaveConfig()
        {
            IniConfig.Write("Pipes", "MfcPipe", MfcPipeTextBox.Text.Trim());
            IniConfig.Write("Pipes", "ChamberPipe", ChamberPipeTextBox.Text.Trim());
            IniConfig.Write("Pipes", "SelfPipe", SelfPipeTextBox.Text.Trim());
            IniConfig.Write("Run", "Repeat", RepeatEdit.Text.Trim());
        }

        private void SaveTasks()
        {
            SaveConfig();
            TaskListCodec.Save(_tasks);
        }

        /// <summary>把当前管道名和任务列表导出到用户选择的 INI 文件。</summary>
        private void OnExportConfigClicked(object sender, RoutedEventArgs e)
        {
            var dlg = new SaveFileDialog
            {
                FileName = "task_manager.ini",
                DefaultExt = ".ini",
                Filter = "INI files (*.ini)|*.ini|All files (*.*)|*.*"
            };
            if (dlg.ShowDialog(this) != true)
            {
                return;
            }

            try
            {
                IniConfig.Write(dlg.FileName, "Pipes", "MfcPipe", MfcPipeTextBox.Text.Trim());
                IniConfig.Write(dlg.FileName, "Pipes", "ChamberPipe", ChamberPipeTextBox.Text.Trim());
                IniConfig.Write(dlg.FileName, "Pipes", "SelfPipe", SelfPipeTextBox.Text.Trim());
                IniConfig.Write(dlg.FileName, "Run", "Repeat", RepeatEdit.Text.Trim());
                TaskListCodec.Save(_tasks, dlg.FileName);
                UpdateStatus("Config exported to " + dlg.FileName);
            }
            catch (Exception ex)
            {
                MessageBox.Show("Failed to export config: " + ex.Message, "Task Manager",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        /// <summary>从用户选择的 INI 文件载入管道名和任务列表并应用。</summary>
        private void OnLoadConfigClicked(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog
            {
                DefaultExt = ".ini",
                Filter = "INI files (*.ini)|*.ini|All files (*.*)|*.*"
            };
            if (dlg.ShowDialog(this) != true)
            {
                return;
            }

            try
            {
                MfcPipeTextBox.Text = IniConfig.Read(dlg.FileName, "Pipes", "MfcPipe", DefaultMfcPipe);
                ChamberPipeTextBox.Text = IniConfig.Read(dlg.FileName, "Pipes", "ChamberPipe", DefaultChamberPipe);
                SelfPipeTextBox.Text = IniConfig.Read(dlg.FileName, "Pipes", "SelfPipe", DefaultSelfPipe);
                string repeat = IniConfig.Read(dlg.FileName, "Run", "Repeat", "1");
                int repeatCount;
                if (int.TryParse(repeat, NumberStyles.Integer, CultureInfo.InvariantCulture, out repeatCount)
                    && repeatCount >= 1)
                {
                    RepeatEdit.Text = repeatCount.ToString(CultureInfo.InvariantCulture);
                }

                _tasks.Clear();
                _tasks.AddRange(TaskListCodec.Load(dlg.FileName));
                RefreshTaskList();

                // 持久化到默认 ini，重启后仍生效。
                SaveTasks();
                UpdateStatus("Config loaded from " + dlg.FileName);
            }
            catch (Exception ex)
            {
                MessageBox.Show("Failed to load config: " + ex.Message, "Task Manager",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        // ================= Pipe client (MFC / chamber) =================

        /// <summary>
        /// Send one JSON request to a named pipe and return the response line.
        /// Throws on timeout / failure.
        /// </summary>
        private static string PipeRequest(string pipeName, string jsonRequest, int timeoutMs = PipeTimeoutMs)
        {
            using (var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut))
            {
                pipe.Connect(timeoutMs);

                StreamReader reader = null;
                StreamWriter writer = null;
                try
                {
                    reader = new StreamReader(pipe);
                    // Writer must be disposed BEFORE the reader: disposing the
                    // reader first closes the pipe, and the writer's final
                    // flush would then throw "Cannot access a closed pipe" and
                    // mask the real result.
                    writer = new StreamWriter(pipe) { AutoFlush = true };

                    writer.WriteLine(jsonRequest);
                    string resp = reader.ReadLine();
                    if (resp == null)
                    {
                        throw new IOException("Empty response from pipe '" + pipeName
                            + "' (is the control program running?)");
                    }
                    return resp;
                }
                finally
                {
                    // Dispose in a safe order and never let a dispose-time
                    // exception overwrite the real error.
                    try { if (writer != null) writer.Dispose(); } catch { }
                    try { if (reader != null) reader.Dispose(); } catch { }
                }
            }
        }

        /// <summary>Send a request and check the Ok flag. Returns the error string when not Ok.</summary>
        private static string PipeAction(string pipeName, string jsonRequest)
        {
            string resp = PipeRequest(pipeName, jsonRequest);
            var obj = Json.Deserialize<Dictionary<string, object>>(resp);
            if (obj != null && obj.ContainsKey("Ok") && obj["Ok"] is bool && (bool)obj["Ok"])
            {
                return null;
            }
            string err = "unknown response";
            if (obj != null && obj.ContainsKey("Error"))
            {
                err = obj["Error"] as string ?? "unknown error";
            }
            return err;
        }

        private static string JsonNum(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

        // ================= Task runner =================

        private void StartButton_Click(object sender, RoutedEventArgs e)
        {
            if (_running) return;

            int repeat;
            if (!int.TryParse(RepeatEdit.Text.Trim(), out repeat) || repeat < 1)
            {
                MessageBox.Show("Repeat count must be a positive integer.", "Task Manager",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            SaveConfig(); // persist pipe names before running

            // Snapshot the pipe names on the UI thread so the background runner
            // never touches UI controls (which would throw a cross-thread error).
            _runMfcPipe = MfcPipeTextBox.Text.Trim();
            _runChamberPipe = ChamberPipeTextBox.Text.Trim();
            _chamberPipeName = _runChamberPipe;
            _runRepeatCount = repeat;

            _stopRequested = false;
            _paused = false;
            _waitingActive = false;
            _running = true;
            StartButton.IsEnabled = false;
            StopButton.IsEnabled = true;
            // 任务执行期间禁止修改管道名称。
            MfcPipeTextBox.IsEnabled = false;
            ChamberPipeTextBox.IsEnabled = false;
            LoadConfigBtn.IsEnabled = false;
            ExportConfigBtn.IsEnabled = false;
            RepeatEdit.IsEnabled = false;
            UpdateStatus(repeat > 1 ? "Running... (repeat " + repeat + ")" : "Running...");

            _runnerThread = new Thread(RunTaskList) { IsBackground = true, Name = "TaskRunner" };
            _runnerThread.Start();
        }

        private void StopButton_Click(object sender, RoutedEventArgs e)
        {
            _stopRequested = true;
            UpdateStatus("Stopping...");
        }

        /// <summary>暂停/恢复当前的 Wait seconds 任务（仅等待期间按钮可用）。</summary>
        private void OnPauseClicked(object sender, RoutedEventArgs e)
        {
            _paused = !_paused;
            PauseButton.Content = _paused ? "Resume" : "Pause";
        }

        private void RunTaskList()
        {
            int repeat = _runRepeatCount;
            for (int pass = 1; pass <= repeat; pass++)
            {
                if (_stopRequested) break;

                for (int i = 0; i < _tasks.Count; i++)
                {
                    if (_stopRequested) break;

                    _currentIndex = i;
                    UpdateTaskHighlight();
                    string prefix = repeat > 1 ? "Pass " + pass + "/" + repeat + " - " : "";
                    UpdateStatus(prefix + "Task " + (i + 1) + "/" + _tasks.Count + ": " + Describe(_tasks[i]));

                    string result;
                    while (true)
                    {
                        result = RunOneTask(_tasks[i]);
                        if (result == null || _stopRequested)
                        {
                            break;
                        }

                        // 任务失败：记录日志、弹窗提醒并暂停，等待用户选择。
                        UpdateStatus(prefix + "Task " + (i + 1) + " failed: " + result);
                        LogTaskFailure(i + 1, _tasks[i], result);

                        if (AskOnTaskFailure(i + 1, result) != TaskFailureAction.Retry)
                        {
                            break; // Skip → 下一个任务；Abort → _stopRequested 已置位
                        }
                        // Retry → 重新执行当前任务
                    }

                    if (_stopRequested) break;
                }

                if (_stopRequested) break;
            }

            _currentIndex = -1;
            _running = false;
            UpdateTaskHighlight();

            Dispatcher.BeginInvoke((Action)(() =>
            {
                StartButton.IsEnabled = true;
                StopButton.IsEnabled = false;
                MfcPipeTextBox.IsEnabled = true;
                ChamberPipeTextBox.IsEnabled = true;
                LoadConfigBtn.IsEnabled = true;
                ExportConfigBtn.IsEnabled = true;
                RepeatEdit.IsEnabled = true;
                UpdateStatus(_stopRequested ? "Stopped." : "Finished.");
            }));
        }

        private enum TaskFailureAction { Retry, Skip, Abort }

        /// <summary>
        /// 任务失败时弹窗提醒（模态框阻塞任务线程 = 暂停执行），返回用户选择。
        /// Yes=重试当前任务，No=跳过继续，Cancel=中止本次运行；Stop 优先于选择。
        /// </summary>
        private TaskFailureAction AskOnTaskFailure(int taskNumber, string error)
        {
            MessageBoxResult res = Dispatcher.Invoke(() => MessageBox.Show(this,
                "Task " + taskNumber + " failed:\n\n" + error
                + "\n\nExecution is paused.\n\nYes = retry this task\nNo = skip and continue\nCancel = abort run",
                "Task Failed",
                MessageBoxButton.YesNoCancel,
                MessageBoxImage.Warning,
                MessageBoxResult.No));

            if (_stopRequested)
            {
                return TaskFailureAction.Abort;
            }

            switch (res)
            {
                case MessageBoxResult.Yes:
                    return TaskFailureAction.Retry;
                case MessageBoxResult.No:
                    return TaskFailureAction.Skip;
                default:
                    _stopRequested = true;
                    return TaskFailureAction.Abort;
            }
        }

        /// <summary>
        /// Run a single task. Returns an error string on failure, or null on success.
        /// A failed task pauses execution and prompts the user (retry / skip / abort).
        /// </summary>
        private string RunOneTask(TaskItem t)
        {
            try
            {
                switch (t.Type)
                {
                    case TaskType.WaitSeconds:
                    {
                        int totalMs = (int)(t.Seconds * 1000);
                        _waitingActive = true;
                        int startTick = Environment.TickCount;
                        int pauseAccumMs = 0;      // 累计暂停时长，不计入等待时间
                        int pauseStartTick = -1;
                        int lastBeepSecond = -1;
                        try
                        {
                            while (!_stopRequested)
                            {
                                int now = Environment.TickCount;
                                if (_paused)
                                {
                                    if (pauseStartTick < 0)
                                    {
                                        pauseStartTick = now;
                                    }
                                }
                                else if (pauseStartTick >= 0)
                                {
                                    pauseAccumMs += now - pauseStartTick;
                                    pauseStartTick = -1;
                                }

                                int elapsedMs = unchecked(now - startTick - pauseAccumMs);
                                if (elapsedMs >= totalMs)
                                {
                                    break;
                                }

                                bool isPaused = pauseStartTick >= 0;
                                double elapsedSeconds = Math.Floor(elapsedMs / 1000.0);
                                UpdateStatus("Task " + (_currentIndex + 1) + "/" + _tasks.Count
                                    + (isPaused ? ": paused... " : ": waiting... ") + F(elapsedSeconds) + "s");

                                // Beep once per second during the last N seconds (not while paused).
                                if (t.BeepSeconds > 0 && !isPaused)
                                {
                                    double elapsedSec = elapsedMs / 1000.0;
                                    if (elapsedSec >= t.Seconds - t.BeepSeconds)
                                    {
                                        int sec = (int)Math.Floor(elapsedSec);
                                        if (sec != lastBeepSecond)
                                        {
                                            lastBeepSecond = sec;
                                            try
                                            {
                                                Beep(1000, 200); // 1 kHz, 200 ms
                                            }
                                            catch { }
                                        }
                                    }
                                }

                                Thread.Sleep(200);
                            }
                        }
                        finally
                        {
                            _waitingActive = false;
                            _paused = false;
                        }
                        return null;
                    }

                    case TaskType.MfcMix:
                    {
                        _lastMfcTask = Describe(t);
                        string mfcPipe = _runMfcPipe;
                        string e1 = PipeAction(mfcPipe, "{\"cmd\":\"set_total_flow\",\"value\":" + JsonNum(t.TotalFlow) + "}");
                        if (e1 != null) return "set_total_flow: " + e1;
                        string e2 = PipeAction(mfcPipe, "{\"cmd\":\"set_source_conc\",\"value\":" + JsonNum(t.SourceConc) + "}");
                        if (e2 != null) return "set_source_conc: " + e2;
                        string e3 = PipeAction(mfcPipe, "{\"cmd\":\"set_target_conc\",\"value\":" + JsonNum(t.TargetConc) + "}");
                        if (e3 != null) return "set_target_conc: " + e3;
                        string e4 = PipeAction(mfcPipe, "{\"cmd\":\"set_gas_mixing\"}");
                        if (e4 != null) return "set_gas_mixing: " + e4;
                        return null;
                    }

                    case TaskType.MfcSetpoints:
                    {
                        _lastMfcTask = Describe(t);
                        string mfcPipe = _runMfcPipe;
                        string e1 = PipeAction(mfcPipe, "{\"cmd\":\"set_setpoint\",\"role\":\"target\",\"value\":" + JsonNum(t.TargetFlow) + "}");
                        if (e1 != null) return "set target setpoint: " + e1;
                        string e2 = PipeAction(mfcPipe, "{\"cmd\":\"set_setpoint\",\"role\":\"background\",\"value\":" + JsonNum(t.BackgroundFlow) + "}");
                        if (e2 != null) return "set background setpoint: " + e2;
                        return null;
                    }

                    case TaskType.ChamberSetTemp:
                    {
                        string ch = _runChamberPipe;
                        string e1 = PipeAction(ch, "{\"cmd\":\"set_temp\",\"value\":" + JsonNum(t.Value) + "}");
                        return e1 != null ? "set_temp: " + e1 : null;
                    }

                    case TaskType.ChamberSetHumidity:
                    {
                        string ch = _runChamberPipe;
                        string e1 = PipeAction(ch, "{\"cmd\":\"set_humidity\",\"value\":" + JsonNum(t.Value) + "}");
                        return e1 != null ? "set_humidity: " + e1 : null;
                    }

                    case TaskType.ChamberStart:
                    {
                        string ch = _runChamberPipe;
                        string e1 = PipeAction(ch, "{\"cmd\":\"start\"}");
                        return e1 != null ? "start: " + e1 : null;
                    }

                    case TaskType.ChamberStop:
                    {
                        string ch = _runChamberPipe;
                        string e1 = PipeAction(ch, "{\"cmd\":\"stop\"}");
                        return e1 != null ? "stop: " + e1 : null;
                    }

                    case TaskType.ChamberWaitTemp:
                        return WaitForCondition("temp", t, t.Value, t.Tolerance);

                    case TaskType.ChamberWaitHumidity:
                        return WaitForCondition("hum", t, t.Value, t.Tolerance);

                    case TaskType.ChamberStartTempRamp:
                    {
                        string ch = _runChamberPipe;
                        string e1 = PipeAction(ch, "{\"cmd\":\"start_temp_ramp\",\"value\":"
                            + JsonNum(t.Value) + ",\"end\":" + JsonNum(t.EndValue)
                            + ",\"duration\":" + JsonNum(t.DurationSeconds) + "}");
                        return e1 != null ? "start_temp_ramp: " + e1 : null;
                    }

                    case TaskType.ChamberStartHumRamp:
                    {
                        string ch = _runChamberPipe;
                        string e1 = PipeAction(ch, "{\"cmd\":\"start_hum_ramp\",\"value\":"
                            + JsonNum(t.Value) + ",\"end\":" + JsonNum(t.EndValue)
                            + ",\"duration\":" + JsonNum(t.DurationSeconds) + "}");
                        return e1 != null ? "start_hum_ramp: " + e1 : null;
                    }

                    case TaskType.ChamberSetFan:
                    {
                        string ch = _runChamberPipe;
                        string e1 = PipeAction(ch, "{\"cmd\":\"set_fan\",\"value\":"
                            + JsonNum(t.Value) + "}");
                        return e1 != null ? "set_fan: " + e1 : null;
                    }

                    default:
                        return "unknown task type";
                }
            }
            catch (Exception ex)
            {
                return ex.Message;
            }
        }

        /// <summary>Wait for the chamber temperature/humidity condition, polling get_status.</summary>
        private string WaitForCondition(string what, TaskItem t, double target, double tol)
        {
            string ch = _runChamberPipe;
            bool isTemp = what == "temp";

            long timeoutMs = t.TimeoutSeconds > 0 ? (long)(t.TimeoutSeconds * 1000) : -1;
            long deadline = timeoutMs > 0 ? Environment.TickCount + timeoutMs : long.MaxValue;

            while (!_stopRequested)
            {
                if (Environment.TickCount > deadline)
                {
                    return "timeout waiting for chamber " + what;
                }

                double val;
                string err = ReadChamberValue(ch, isTemp, out val);
                if (err != null)
                {
                    return err;
                }

                if (Math.Abs(val - target) <= tol)
                {
                    return null;
                }

                WaitWithStop(WaitPollMs);
            }
            return null; // stopped
        }

        /// <summary>Read the current chamber temperature or humidity via get_status.</summary>
        private static string ReadChamberValue(string pipeName, bool isTemp, out double value)
        {
            value = 0;
            string resp = PipeRequest(pipeName, "{\"cmd\":\"get_status\"}");
            var obj = Json.Deserialize<Dictionary<string, object>>(resp);
            if (obj == null || !obj.ContainsKey("Ok") || !(bool)obj["Ok"])
            {
                string err = obj != null && obj.ContainsKey("Error") ? (obj["Error"] as string ?? "unknown") : "unknown error";
                return "get_status: " + err;
            }
            string key = isTemp ? "CurTemp" : "CurHum";
            if (!obj.ContainsKey(key))
            {
                return "get_status: missing field " + key;
            }
            object raw = obj[key];
            if (!TryGetJsonNumber(raw, out value))
            {
                return "get_status: bad " + key + " value";
            }
            return null;
        }

        /// <summary>
        /// 把 JavaScriptSerializer 反序列化出的 JSON 数值转换为 double。
        /// 整数会变成 Int32，小数会变成 Decimal，必须全部兼容。
        /// </summary>
        private static bool TryGetJsonNumber(object raw, out double value)
        {
            if (raw is int)
            {
                value = (int)raw;
                return true;
            }
            if (raw is long)
            {
                value = (long)raw;
                return true;
            }
            if (raw is double)
            {
                value = (double)raw;
                return true;
            }
            if (raw is decimal)
            {
                value = (double)(decimal)raw;
                return true;
            }
            if (raw is float)
            {
                value = (float)raw;
                return true;
            }
            value = 0;
            return false;
        }

        /// <summary>
        /// 查询一次 chamber 管道并读取当前温度与湿度。
        /// 返回 false 表示 chamber 不可达或没有状态。
        /// 温度/湿度各自可选：只支持温度的设备（如 yixing_chamber）没有 CurHum 时，
        /// 湿度保持 null，温度仍正常返回。
        /// </summary>
        private bool TryReadChamberStatus(out double? temp, out double? hum)
        {
            temp = null;
            hum = null;

            string pipeName = _chamberPipeName;
            if (string.IsNullOrEmpty(pipeName))
            {
                return false;
            }

            try
            {
                string resp = PipeRequest(pipeName, "{\"cmd\":\"get_status\"}", 1500);
                var obj = Json.Deserialize<Dictionary<string, object>>(resp);
                if (obj == null || !obj.ContainsKey("Ok") || !(bool)obj["Ok"])
                {
                    return false;
                }

                bool hasAny = false;
                if (obj.ContainsKey("CurTemp"))
                {
                    double v;
                    if (TryGetJsonNumber(obj["CurTemp"], out v))
                    {
                        temp = v;
                        hasAny = true;
                    }
                }
                if (obj.ContainsKey("CurHum"))
                {
                    double v;
                    if (TryGetJsonNumber(obj["CurHum"], out v))
                    {
                        hum = v;
                        hasAny = true;
                    }
                }
                return hasAny;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 每秒由后台定时器调用：查询 chamber 状态并缓存；
        /// 查询失败时缓存置为 null。
        /// </summary>
        private void OnChamberStatusTick(object state)
        {
            double? temp, hum;
            if (TryReadChamberStatus(out temp, out hum))
            {
                _chamberSnapshot = new ChamberSnapshot
                {
                    HasStatus = true,
                    Temp = temp,
                    Hum = hum
                };
            }
            else
            {
                _chamberSnapshot = null;
            }
        }

        /// <summary>
        /// Sleep in small increments so the Stop button can interrupt promptly.
        /// Informs <paramref name="onProgress"/> with the remaining milliseconds
        /// after each step (used to display the remaining seconds).
        /// </summary>
        private void WaitWithStop(int durationMs, Action<int> onProgress = null)
        {
            int remaining = durationMs;
            while (remaining > 0 && !_stopRequested)
            {
                int step = Math.Min(remaining, 200);
                Thread.Sleep(step);
                remaining -= step;
                if (onProgress != null)
                {
                    onProgress(remaining);
                }
            }
        }

        private void UpdateStatus(string status)
        {
            Dispatcher.BeginInvoke((Action)(() =>
            {
                StatusText.Text = status ?? "";
                _statusText = status ?? "";
                // Pause 仅在 Wait seconds 等待期间可用；内容随 _paused 切换。
                if (PauseButton != null)
                {
                    PauseButton.IsEnabled = _running && _waitingActive && !_stopRequested;
                    PauseButton.Content = _paused ? "Resume" : "Pause";
                }
            }));
        }

        /// <summary>
        /// Append a task-failure line to log.txt next to the executable.
        /// </summary>
        private static void LogTaskFailure(int taskNumber, TaskItem t, string error)
        {
            try
            {
                lock (LogLock)
                {
                    string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "log.txt");
                    string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                        + "  Task " + taskNumber + " failed: " + error
                        + "  |  " + Describe(t);
                    File.AppendAllText(path, line + Environment.NewLine);
                }
            }
            catch
            {
                // Logging must never break the task runner.
            }
        }

        // ================= Self named pipe server =================

        private void StartSelfPipeServer()
        {
            string pipeName = SelfPipeTextBox.Text.Trim();
            if (string.IsNullOrEmpty(pipeName)) return;

            _pipeRunning = true;
            _pipeAcceptThread = new Thread(() => SelfPipeAcceptLoop(pipeName))
            {
                IsBackground = true,
                Name = "TaskManagerPipeAccept"
            };
            _pipeAcceptThread.Start();
        }

        private void StopSelfPipeServer()
        {
            _pipeRunning = false;
            try
            {
                if (_pipeAcceptThread != null && _pipeAcceptThread.IsAlive)
                {
                    using (var wake = new NamedPipeClientStream(".", SelfPipeTextBox.Text.Trim(), PipeDirection.In))
                    {
                        wake.Connect(100);
                    }
                    _pipeAcceptThread.Join(200);
                }
            }
            catch
            {
                // No client-side wake-up possible.
            }
            _pipeAcceptThread = null;
        }

        private void SelfPipeAcceptLoop(string pipeName)
        {
            while (_pipeRunning)
            {
                NamedPipeServerStream server = null;
                try
                {
                    server = new NamedPipeServerStream(
                        pipeName,
                        PipeDirection.InOut,
                        10,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous);
                    server.WaitForConnection();

                    var handler = new Thread(() => HandleSelfClient(server))
                    {
                        IsBackground = true,
                        Name = "TaskManagerPipeClient"
                    };
                    handler.Start();
                }
                catch
                {
                    if (server != null) server.Dispose();
                    if (!_pipeRunning) break;
                }
            }
        }

        private void HandleSelfClient(NamedPipeServerStream server)
        {
            try
            {
                using (server)
                using (var reader = new StreamReader(server))
                using (var writer = new StreamWriter(server) { AutoFlush = true })
                {
                    string line;
                    while (_pipeRunning && (line = reader.ReadLine()) != null)
                    {
                        if (line.Trim().Length == 0) continue;
                        string response = ProcessSelfRequest(line.Trim());
                        writer.WriteLine(response);
                    }
                }
            }
            catch
            {
                // Client disconnected.
            }
        }

        private string ProcessSelfRequest(string json)
        {
            var ser = new JavaScriptSerializer();
            try
            {
                var req = ser.Deserialize<SelfPipeRequest>(json);
                if (req == null || string.IsNullOrEmpty(req.Cmd))
                {
                    return ser.Serialize(new SelfPipeResponse { Ok = "invalid request" });
                }

                switch (req.Cmd.ToLowerInvariant())
                {
                    case "get_status":
                        return ser.Serialize(BuildSelfStatus());

                    case "start":
                        Dispatcher.BeginInvoke((Action)(() => StartButton_Click(StartButton, new RoutedEventArgs())));
                        return ser.Serialize(new SelfPipeResponse { Ok = "true" });

                    case "stop":
                        _stopRequested = true;
                        return ser.Serialize(new SelfPipeResponse { Ok = "true" });

                    default:
                        return ser.Serialize(new SelfPipeResponse { Ok = "unknown command: " + req.Cmd });
                }
            }
            catch (Exception ex)
            {
                return ser.Serialize(new SelfPipeResponse { Ok = "bad request: " + ex.Message });
            }
        }

        private SelfPipeResponse BuildSelfStatus()
        {
            // 直接使用每秒缓存的状态，避免 get_status 阻塞。
            ChamberSnapshot snap = _chamberSnapshot;

            return new SelfPipeResponse
            {
                Ok = "true",
                Running = _statusText,
                ChamberTemp = snap != null ? snap.Temp : null,
                ChamberHum = snap != null ? snap.Hum : null,
                LastMfcTask = _lastMfcTask
            };
        }

        /// <summary>每秒轮询 chamber 得到的不可变状态快照。</summary>
        private sealed class ChamberSnapshot
        {
            public bool HasStatus;
            public double? Temp;
            public double? Hum;
        }
    }

    // ================= Helper types =================

    public class TypeOption
    {
        public TaskType Type { get; }
        public string Label { get; }

        public TypeOption(TaskType type, string label)
        {
            Type = type;
            Label = label;
        }

        public override string ToString() => Label;
    }

    public class TaskListEntry : INotifyPropertyChanged
    {
        private bool _isCurrent;

        public TaskItem Task { get; }
        public string Description { get; }

        /// <summary>True while this task is the one being executed.</summary>
        public bool IsCurrent
        {
            get { return _isCurrent; }
            set
            {
                if (_isCurrent == value) return;
                _isCurrent = value;
                PropertyChangedEventHandler handler = PropertyChanged;
                if (handler != null)
                {
                    handler(this, new PropertyChangedEventArgs("IsCurrent"));
                }
            }
        }

        public event PropertyChangedEventHandler PropertyChanged;

        public TaskListEntry(TaskItem task, string description)
        {
            Task = task;
            Description = description;
        }

        public override string ToString() => Description;
    }

    public class SelfPipeRequest
    {
        public string Cmd { get; set; }
    }

    public class SelfPipeResponse
    {
        /// <summary>成功为 "true"；出错时存放错误信息。</summary>
        public string Ok { get; set; }
        public string Running { get; set; }

        /// <summary>Current chamber temperature (°C), null when no cached status.</summary>
        public double? ChamberTemp { get; set; }

        /// <summary>Current chamber humidity (%RH), null when no cached status.</summary>
        public double? ChamberHum { get; set; }

        /// <summary>Content of the last task that operated on the MFC.</summary>
        public string LastMfcTask { get; set; }
    }
}
