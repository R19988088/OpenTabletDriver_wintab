using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace OpenTabletDriver.Slim
{
    /// <summary>
    /// 按键页：左边一支笔示意四个可映射位置，右边每行一个动作按钮。
    /// 动作按钮点一下循环换内置动作；后面的 ＋ 点一下进入录制，按下键盘或鼠标键
    /// 就把它记成自定义动作（按钮上直接显示具体按键），此时 ＋ 变成 ×，点 × 删除自定义。
    /// </summary>
    public sealed class ButtonsPage : Grid
    {
        private readonly ButtonsConfig _config;
        private readonly SlimHost _host;

        private Row? _capturing;
        private EventHandler<KeyEventArgs>? _keyHandler;
        private EventHandler<PointerPressedEventArgs>? _pointerHandler;

        public ButtonsPage(SlimHost host)
        {
            _host = host;
            _config = host.Buttons;

            ColumnDefinitions = new ColumnDefinitions("*,Auto");
            RowDefinitions = new RowDefinitions("Auto,Auto");

            var pen = new PenView { Margin = new Thickness(4, 4, 16, 0) };
            SetColumn(pen, 0);
            Children.Add(pen);

            var rows = new StackPanel
            {
                Spacing = 12,
                Width = 258,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 40, 0, 0)
            };

            rows.Children.Add(BindingRow("笔尖", () => _config.Tip, v => _config.Tip = v,
                () => _config.TipCustom, v => _config.TipCustom = v));
            rows.Children.Add(BindingRow("下侧键", () => _config.Barrel1, v => _config.Barrel1 = v,
                () => _config.Barrel1Custom, v => _config.Barrel1Custom = v));
            rows.Children.Add(BindingRow("上侧键", () => _config.Barrel2, v => _config.Barrel2 = v,
                () => _config.Barrel2Custom, v => _config.Barrel2Custom = v));
            rows.Children.Add(FixedRow("橡皮擦", "橡皮擦"));

            SetColumn(rows, 1);
            Children.Add(rows);

            // 笔下面那块：数位板自己的 8 个 ExpressKey + 触控环，跨两列铺在下方
            var tablet = TabletSection();
            SetRow(tablet, 1);
            SetColumnSpan(tablet, 2);
            Children.Add(tablet);

            DetachedFromVisualTree += (_, _) => CancelCapture();
        }

        /// <summary>普通行：名称 + 动作按钮 + ＋/×，三列都定宽，保证每行对齐。</summary>
        private Control BindingRow(string label, Func<string> read, Action<string> write,
            Func<string> readCustom, Action<string> writeCustom)
        {
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("52,8,*,8,26") };

            grid.Children.Add(new TextBlock
            {
                Text = label,
                FontSize = 13,
                Foreground = Palette.InkBrush,
                VerticalAlignment = VerticalAlignment.Center
            });

            var chip = new Chip();
            Grid.SetColumn(chip, 2);
            grid.Children.Add(chip);

            var row = new Row(this, chip, read, write, readCustom, writeCustom);

            var toggle = MakeToggle(row, 26);
            Grid.SetColumn(toggle, 4);
            grid.Children.Add(toggle);
            row.Refresh();
            return grid;
        }

        private Control FixedRow(string label, string text)
        {
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("52,8,*,8,26") };

            grid.Children.Add(new TextBlock
            {
                Text = label,
                FontSize = 13,
                Foreground = Palette.InkBrush,
                VerticalAlignment = VerticalAlignment.Center
            });

            var chip = new Chip { IsEnabled = false, Text = text };
            Grid.SetColumn(chip, 2);
            grid.Children.Add(chip);
            return grid;
        }

        /// <summary>＋ / × 那个小方块：有自定义就显示 ×，点一下删掉；没有就是 ＋，点一下开始录。</summary>
        private Chip MakeToggle(Row row, double width)
        {
            var toggle = new Chip { Width = width, Padding = new Thickness(0) };
            toggle.Text = row.Custom.Length > 0 ? "×" : "＋";
            toggle.Clicked += () =>
            {
                if (row.Custom.Length > 0)
                    row.ClearCustom();
                else
                    StartCapture(row);
            };

            row.Toggle = toggle;
            return toggle;
        }

        // ---- 数位板部分：上排 4 个、下排 4 个、触控环、中心键 ----

        private Control TabletSection()
        {
            var panel = new StackPanel
            {
                Spacing = 8,
                Margin = new Thickness(4, 20, 4, 12)
            };

            panel.Children.Add(new TextBlock
            {
                Text = "数位板按键",
                FontSize = 14,
                Foreground = Palette.InkBrush,
                Margin = new Thickness(0, 0, 0, 2)
            });

            panel.Children.Add(KeyStrip("上排", 0));
            panel.Children.Add(KeyStrip("下排", 4));
            panel.Children.Add(RingRow());
            panel.Children.Add(CenterRow());
            return panel;
        }

        /// <summary>
        /// 一行 4 个键，顺序和板子上从左到右一致。
        /// 4 个键平均分掉剩下的宽度，窗口拉窄时每个键跟着变窄，第 4 个不会被挤出可视区。
        /// </summary>
        private Control KeyStrip(string caption, int start)
        {
            var strip = new Grid { ColumnDefinitions = new ColumnDefinitions("40,*") };

            strip.Children.Add(new TextBlock
            {
                Text = caption,
                FontSize = 12,
                Foreground = Palette.InkDimBrush,
                VerticalAlignment = VerticalAlignment.Center
            });

            var cells = new Grid { ColumnDefinitions = new ColumnDefinitions("*,4,*,4,*,4,*") };
            for (var i = 0; i < 4; i++)
            {
                var cell = KeyCell(start + i);
                SetColumn(cell, i * 2);
                cells.Children.Add(cell);
            }

            SetColumn(cells, 1);
            strip.Children.Add(cells);
            return strip;
        }

        /// <summary>单个 ExpressKey：一个动作按钮 + 一个小 ＋，交互和笔那四行完全一样。</summary>
        private Control KeyCell(int index)
        {
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,4,20") };

            var chip = new Chip();
            grid.Children.Add(chip);

            var row = new Row(this, chip,
                () => _config.AuxKeyAt(index), v => _config.SetAuxKey(index, v),
                () => _config.AuxCustomAt(index), v => _config.SetAuxCustom(index, v));

            var toggle = MakeToggle(row, 20);
            SetColumn(toggle, 2);
            grid.Children.Add(toggle);

            row.Refresh();
            return grid;
        }

        /// <summary>触控环：默认关；关着的时候功能按钮是灰的，但仍可以先选好功能再打开。</summary>
        private Control RingRow()
        {
            var strip = new Grid { ColumnDefinitions = new ColumnDefinitions("40,*") };

            strip.Children.Add(new TextBlock
            {
                Text = "触控环",
                FontSize = 12,
                Foreground = Palette.InkDimBrush,
                VerticalAlignment = VerticalAlignment.Center
            });

            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };

            var toggle = new ToggleSwitch
            {
                OnContent = string.Empty,
                OffContent = string.Empty,
                MinWidth = 40,
                IsChecked = _config.RingEnabled,
                VerticalAlignment = VerticalAlignment.Center
            };
            content.Children.Add(toggle);

            content.Children.Add(new TextBlock
            {
                Text = "功能",
                FontSize = 12,
                Foreground = Palette.InkDimBrush,
                VerticalAlignment = VerticalAlignment.Center
            });

            var function = new Chip { Width = 84 };
            content.Children.Add(function);

            void RefreshRing()
            {
                function.Text = _config.RingFunction;
                function.Opacity = _config.RingEnabled ? 1 : 0.45;
            }

            toggle.PropertyChanged += (_, e) =>
            {
                if (e.Property != ToggleSwitch.IsCheckedProperty)
                    return;

                _config.RingEnabled = toggle.IsChecked == true;
                _config.Save();
                RefreshRing();
            };

            function.Clicked += () =>
            {
                _config.RingFunction = ButtonsConfig.NextRing(_config.RingFunction);
                _config.Save();
                RefreshRing();
            };

            RefreshRing();
            SetColumn(content, 1);
            strip.Children.Add(content);
            return strip;
        }

        /// <summary>触控环中间那个圆按键，和笔按键一样点着换动作、＋ 录自定义。</summary>
        private Control CenterRow()
        {
            var strip = new Grid { ColumnDefinitions = new ColumnDefinitions("40,*") };

            strip.Children.Add(new TextBlock
            {
                Text = "中心键",
                FontSize = 12,
                Foreground = Palette.InkDimBrush,
                VerticalAlignment = VerticalAlignment.Center
            });

            var cell = new Grid { ColumnDefinitions = new ColumnDefinitions("*,4,20") };

            var chip = new Chip();
            cell.Children.Add(chip);

            var row = new Row(this, chip,
                () => _config.CenterKey, v => _config.CenterKey = v,
                () => _config.CenterCustom, v => _config.CenterCustom = v);

            var toggle = MakeToggle(row, 20);
            SetColumn(toggle, 2);
            cell.Children.Add(toggle);

            row.Refresh();
            SetColumn(cell, 1);
            strip.Children.Add(cell);
            return strip;
        }

        // ---- 录制 ----

        private void StartCapture(Row row)
        {
            CancelCapture();

            _capturing = row;
            row.ShowCapturing();

            var top = TopLevel.GetTopLevel(this);
            if (top == null)
                return;

            _keyHandler = (_, e) =>
            {
                if (e.KeyModifiers == KeyModifiers.None && IsModifierKey(e.Key))
                    return;

                var name = KeyName(e.Key);
                if (string.IsNullOrEmpty(name))
                    return;

                e.Handled = true;
                FinishCapture(BuildText(e.KeyModifiers, name));
            };

            _pointerHandler = (_, e) =>
            {
                var kind = e.GetCurrentPoint(null).Properties.PointerUpdateKind;
                var text = kind switch
                {
                    PointerUpdateKind.LeftButtonPressed => "鼠标左键",
                    PointerUpdateKind.RightButtonPressed => "鼠标右键",
                    PointerUpdateKind.MiddleButtonPressed => "鼠标中键",
                    _ => null
                };

                if (text == null)
                    return;

                e.Handled = true;
                // 按住 Alt/Ctrl 再点鼠标也要记进组合里
                FinishCapture(BuildText(e.KeyModifiers, text));
            };

            // 先让这一次点击结束，不然会立刻把鼠标左键录进去
            Dispatcher.UIThread.Post(() =>
            {
                top.AddHandler(InputElement.KeyDownEvent, _keyHandler!, RoutingStrategies.Tunnel, true);
                top.AddHandler(InputElement.PointerPressedEvent, _pointerHandler!, RoutingStrategies.Tunnel, true);
            });
        }

        private void FinishCapture(string text)
        {
            var row = _capturing;
            CancelCapture();

            if (row == null)
                return;

            row.SetCustom(text);
            _config.Save();
        }

        private void CancelCapture()
        {
            if (TopLevel.GetTopLevel(this) is TopLevel top)
            {
                if (_keyHandler != null)
                    top.RemoveHandler(InputElement.KeyDownEvent, _keyHandler);
                if (_pointerHandler != null)
                    top.RemoveHandler(InputElement.PointerPressedEvent, _pointerHandler);
            }

            _keyHandler = null;
            _pointerHandler = null;
            _capturing?.ShowIdle();
            _capturing = null;
        }

        private static bool IsModifierKey(Key key) =>
            key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift
                or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin;

        private static string BuildText(KeyModifiers modifiers, string key)
        {
            var parts = new System.Collections.Generic.List<string>();
            if (modifiers.HasFlag(KeyModifiers.Control))
                parts.Add("Ctrl");
            if (modifiers.HasFlag(KeyModifiers.Shift))
                parts.Add("Shift");
            if (modifiers.HasFlag(KeyModifiers.Alt))
                parts.Add("Alt");
            if (modifiers.HasFlag(KeyModifiers.Meta))
                parts.Add("Win");
            parts.Add(key);
            return string.Join("+", parts);
        }

        /// <summary>Avalonia 的 Key → 存盘时用的名字。</summary>
        private static string? KeyName(Key key)
        {
            if (key >= Key.A && key <= Key.Z)
                return ((char)('A' + (int)key - (int)Key.A)).ToString();
            if (key >= Key.D0 && key <= Key.D9)
                return ((char)('0' + (int)key - (int)Key.D0)).ToString();
            if (key >= Key.F1 && key <= Key.F12)
                return "F" + (1 + (int)key - (int)Key.F1);

            return key switch
            {
                Key.Space => "Space",
                Key.Enter => "Enter",
                Key.Escape => "Esc",
                Key.Tab => "Tab",
                Key.Back => "Backspace",
                Key.Delete => "Delete",
                Key.Insert => "Insert",
                Key.Home => "Home",
                Key.End => "End",
                Key.PageUp => "PageUp",
                Key.PageDown => "PageDown",
                Key.Up => "Up",
                Key.Down => "Down",
                Key.Left => "Left",
                Key.Right => "Right",
                _ => null
            };
        }

        // ---- 单行状态 ----

        private sealed class Row
        {
            private readonly ButtonsPage _page;
            private readonly Chip _chip;
            private readonly Func<string> _read;
            private readonly Action<string> _write;
            private readonly Func<string> _readCustom;
            private readonly Action<string> _writeCustom;

            public Chip? Toggle { get; set; }
            public string Custom { get; private set; } = string.Empty;

            public Row(ButtonsPage page, Chip chip, Func<string> read, Action<string> write,
                Func<string> readCustom, Action<string> writeCustom)
            {
                _page = page;
                _chip = chip;
                _read = read;
                _write = write;
                _readCustom = readCustom;
                _writeCustom = writeCustom;

                chip.Clicked += () =>
                {
                    if (Custom.Length > 0)
                        return;

                    var next = ButtonsConfig.Next(_read());
                    _write(next);
                    _chip.Text = next;
                    _page._config.Save();
                    _page._host.ApplyMapping();
                };
            }

            public void ShowCapturing() => _chip.Text = "请按键…";

            /// <summary>删掉自定义，回到内置动作。</summary>
            public void ClearCustom()
            {
                _writeCustom(string.Empty);
                _page._config.Save();
                Refresh();
            }

            public void ShowIdle() => _chip.Text = Custom.Length > 0 ? Custom : _read();

            public void SetCustom(string text)
            {
                Custom = text;
                _writeCustom(text);
                _chip.Text = text;
                if (Toggle != null)
                    Toggle.Text = "×";
            }

            public void Refresh()
            {
                Custom = _readCustom();
                _chip.Text = Custom.Length > 0 ? Custom : _read();
                if (Toggle != null)
                    Toggle.Text = Custom.Length > 0 ? "×" : "＋";
                _page._host.ApplyMapping();
            }
        }

        /// <summary>右边那个动作 / ＋ 按钮。</summary>
        private sealed class Chip : Border
        {
            private readonly TextBlock _text;

            public Chip()
            {
                Height = 30;
                CornerRadius = new CornerRadius(6);
                BorderThickness = new Thickness(1);
                BorderBrush = Palette.FieldBorderBrush;
                Background = Palette.HoverBrush;
                HorizontalAlignment = HorizontalAlignment.Stretch;
                Padding = new Thickness(8, 0, 8, 0);

                _text = new TextBlock
                {
                    FontSize = 12,
                    Foreground = Palette.InkSoftBrush,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                Child = _text;

                Cursor = new Cursor(StandardCursorType.Hand);
                PointerPressed += (_, e) =>
                {
                    Clicked?.Invoke();
                    e.Handled = true;
                };
            }

            public event Action? Clicked;

            public string Text
            {
                get => _text.Text ?? string.Empty;
                set => _text.Text = value;
            }
        }
    }
}
