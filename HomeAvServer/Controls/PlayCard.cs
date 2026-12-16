using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net.Http;
using System.Windows.Forms;

namespace HomeAvServer.Controls
{
    public partial class PlayCard : UserControl
    {
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public string FilePath { get; set; }
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public string FileName { get; set; }
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public string Code { get; set; }
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public string CoverImageUrl { get; set; }

        private int _playTimes;
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public int PlayTimes
        {
            get => _playTimes;
            set
            {
                _playTimes = value;
                if (InvokeRequired)
                {
                    Invoke((Action)(() => UpdatePlayCountDisplay(value)));
                    return;
                }
                UpdatePlayCountDisplay(value);
            }
        }

        private void UpdatePlayCountDisplay(int value)
        {
            PlayCountLabel.Text = value > 0 ? value.ToString() : "";
            PlayCountLabel.Visible = value > 0;
        }

        private bool _isSelected;
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                _isSelected = value;
                var color = value ? UiTheme.Accent : UiTheme.Card;
                BackColor = color;
                PlayCardPictureBox.BackColor = color;
                PlayCardBottomPanel.BackColor = color;
            }
        }

        public event EventHandler PlayCardClicked;
        public event EventHandler PlayCardDoubleClicked;

        // Right-click context menu events
        public event EventHandler DeleteLocalFileRequested;
        public event EventHandler RefreshCoverRequested;
        /// <summary>「喜爱」开关（点击左上角 ♥/♡ 或右键菜单）。</summary>
        public event EventHandler FavoriteToggleRequested;
        /// <summary>右键「按维度筛选」：kind = genre/actor/director/publisher/prefix。</summary>
        public event Action<string, string> FilterRequested;

        // 当前卡片的 DB 维度（供右键筛选菜单）
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public List<string> FilterActors { get; set; } = new();
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public List<string> FilterGenres { get; set; } = new();
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public string FilterDirector { get; set; }
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public string FilterPublisher { get; set; }
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public string FilterPrefix { get; set; }

        private Label FavoriteLabel;
        private ToolStripMenuItem FavoriteMenuItem;
        private bool _isFavorite;

        public PlayCard()
        {
            DoubleBuffered = true;
            InitializeComponent();
            WireClickEvents(this);
            SetupContextMenu();
            // 喜爱按钮：左上角覆盖在封面上（放在 WireClickEvents 之后创建，避免点击被当作选中卡片）
            FavoriteLabel = new Label
            {
                AutoSize = false,
                Size = new Size(30, 26),
                Location = new Point(6, 4),
                BackColor = Color.FromArgb(170, 0, 0, 0),
                ForeColor = Color.White,
                Font = new Font("Segoe UI Symbol", 12F, FontStyle.Bold),
                Text = "♡",
                TextAlign = ContentAlignment.MiddleCenter,
                Cursor = Cursors.Hand,
                Visible = false,
            };
            FavoriteLabel.Click += (s, e) => FavoriteToggleRequested?.Invoke(this, EventArgs.Empty);
            Controls.Add(FavoriteLabel);
            FavoriteLabel.BringToFront();
        }

        /// <summary>设置卡片喜爱状态（显示 ♥ 红色 / ♡ 白色）。</summary>
        public void SetFavoriteState(bool favorite)
        {
            if (InvokeRequired)
            {
                Invoke((Action)(() => SetFavoriteState(favorite)));
                return;
            }
            _isFavorite = favorite;
            if (FavoriteLabel != null)
            {
                FavoriteLabel.Text = favorite ? "♥" : "♡";
                FavoriteLabel.ForeColor = favorite ? Color.FromArgb(255, 99, 99) : Color.White;
                FavoriteLabel.Visible = !string.IsNullOrEmpty(Code);
            }
            if (FavoriteMenuItem != null)
                FavoriteMenuItem.Text = favorite ? "取消喜爱" : "加入喜爱";
        }

        public PlayCard(string filePath, string fileName) : this()
        {
            FilePath = filePath;
            FileName = fileName;
            PlayCardLabel.Text = TruncateLabel(fileName, 28);
        }

        private static string TruncateLabel(string text, int maxLength)
        {
            if (text.Length <= maxLength) return text;
            return text.Substring(0, maxLength - 3) + "...";
        }

        public void SetCoverImage(Image image)
        {
            if (InvokeRequired)
            {
                Invoke((Action)(() => SetCoverImage(image)));
                return;
            }

            try
            {
                PlayCardPictureBox.Image?.Dispose();
                PlayCardPictureBox.Image = image;
                PlayCardPictureBox.Refresh();
            }
            catch (Exception ex) { Debug.WriteLine($"[PlayCard.SetCoverImage] {ex.Message}"); }
        }

        public void LoadCoverFromUrl(string imageUrl)
        {
            if (string.IsNullOrEmpty(imageUrl)) return;

            CoverImageUrl = imageUrl;

            _ = Task.Run(async () =>
            {
                try
                {
                    var img = await CoverCache.GetAsync(imageUrl);
                    if (img == null) return;

                    if (!IsDisposed)
                    {
                        SetCoverImage(img);
                    }
                    else
                    {
                        img.Dispose();
                    }
                }
                catch (Exception ex) { Debug.WriteLine($"[PlayCard.LoadCoverFromUrl] {ex.Message}"); }
            });
        }

        /// <summary>优先使用视频同目录同名封面（秒开，无需走 URL）。</summary>
        public void LoadCoverFromFile(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                var img = Image.FromStream(fs);
                SetCoverImage(img);
            }
            catch (Exception ex) { Debug.WriteLine($"[PlayCard.LoadCoverFromFile] {ex.Message}"); }
        }

        private void BuildFilterMenu(ToolStripMenuItem filterMenu)
        {
            filterMenu.DropDownItems.Clear();

            if (FilterGenres != null && FilterGenres.Count > 0)
            {
                var g = new ToolStripMenuItem("类型");
                foreach (var x in FilterGenres)
                {
                    var mi = new ToolStripMenuItem(x);
                    var v = x;
                    mi.Click += (s, e) => FilterRequested?.Invoke("genre", v);
                    g.DropDownItems.Add(mi);
                }
                filterMenu.DropDownItems.Add(g);
            }
            if (FilterActors != null && FilterActors.Count > 0)
            {
                var g = new ToolStripMenuItem("演员");
                foreach (var x in FilterActors)
                {
                    var mi = new ToolStripMenuItem(x);
                    var v = x;
                    mi.Click += (s, e) => FilterRequested?.Invoke("actor", v);
                    g.DropDownItems.Add(mi);
                }
                filterMenu.DropDownItems.Add(g);
            }
            if (!string.IsNullOrEmpty(FilterDirector))
            {
                var v = FilterDirector;
                var mi = new ToolStripMenuItem($"导演：{v}");
                mi.Click += (s, e) => FilterRequested?.Invoke("director", v);
                filterMenu.DropDownItems.Add(mi);
            }
            if (!string.IsNullOrEmpty(FilterPublisher))
            {
                var v = FilterPublisher;
                var mi = new ToolStripMenuItem($"公司：{v}");
                mi.Click += (s, e) => FilterRequested?.Invoke("publisher", v);
                filterMenu.DropDownItems.Add(mi);
            }
            if (!string.IsNullOrEmpty(FilterPrefix))
            {
                var v = FilterPrefix;
                var mi = new ToolStripMenuItem($"番号前缀：{v}");
                mi.Click += (s, e) => FilterRequested?.Invoke("prefix", v);
                filterMenu.DropDownItems.Add(mi);
            }
            if (filterMenu.DropDownItems.Count == 0)
            {
                var none = new ToolStripMenuItem("（无元数据）") { Enabled = false };
                filterMenu.DropDownItems.Add(none);
            }
        }

        private void SetupContextMenu()
        {
            var menu = new ContextMenuStrip();
            var filterMenu = new ToolStripMenuItem("按维度筛选");
            filterMenu.DropDownOpening += (s, e) => BuildFilterMenu(filterMenu);
            menu.Items.Add(filterMenu);
            menu.Items.Add(new ToolStripSeparator());

            FavoriteMenuItem = new ToolStripMenuItem("加入喜爱");
            FavoriteMenuItem.Click += (s, e) => FavoriteToggleRequested?.Invoke(this, EventArgs.Empty);
            menu.Items.Add(FavoriteMenuItem);
            menu.Items.Add(new ToolStripSeparator());

            var refreshCoverItem = new ToolStripMenuItem("刷新封面");
            refreshCoverItem.Click += (s, e) => RefreshCoverRequested?.Invoke(this, EventArgs.Empty);
            menu.Items.Add(refreshCoverItem);

            var deleteItem = new ToolStripMenuItem("删除本地影片");
            deleteItem.Click += (s, e) => DeleteLocalFileRequested?.Invoke(this, EventArgs.Empty);
            menu.Items.Add(deleteItem);

            PlayCardPictureBox.ContextMenuStrip = menu;
            PlayCardBottomPanel.ContextMenuStrip = menu;
            PlayCountLabel.ContextMenuStrip = menu;
            PlayCardLabel.ContextMenuStrip = menu;
            ContextMenuStrip = menu;
        }

        public void SetCardSize(int width, int height)
        {
            Size = new Size(width, height);
            PlayCardBottomPanel.Location = new Point(0, height - PlayCardBottomPanel.Height);
            PlayCardBottomPanel.Width = width;
        }

        private void WireClickEvents(Control parent)
        {
            foreach (Control c in parent.Controls)
            {
                c.Click += (s, e) => PlayCardClicked?.Invoke(this, EventArgs.Empty);
                c.DoubleClick += (s, e) => PlayCardDoubleClicked?.Invoke(this, EventArgs.Empty);
                WireClickEvents(c);
            }
        }
    }
}
