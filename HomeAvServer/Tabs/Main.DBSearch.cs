using HomeAvServer.Controls;
using Managers;
using Managers.Models;
using Managers.Settings;
using System.Diagnostics;

namespace HomeAvServer;

public partial class Main
{
    private async void DBSearchBtn_Click(object sender, EventArgs e)
    {
        try
        {
            var keyword = DBSearchTextBox.Text.Trim();

            if (string.IsNullOrEmpty(keyword))
            {
                MessageBox.Show("请输入番号或前缀", "提示", MessageBoxButtons.OK);
                return;
            }

            await DBSearch(keyword);
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.ToString(), "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void DBSearchTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Enter)
        {
            e.Handled = true;
            e.SuppressKeyPress = true;
            DBSearchBtn.PerformClick();
        }
    }

    private async Task DBSearch(string keyword)
    {
        DBSearchBtn.Enabled = false;
        DBStatusLabel.Text = "搜索中...";

        try
        {
            await LoadFavoritesAsync(force: true);
            var results = await Backend.SearchDatabaseVideosAsync(keyword);

            DBResultPanel.Controls.Clear();

            if (results.Count == 0)
            {
                DBStatusLabel.Text = $"未找到 \"{keyword}\" 的结果";
                return;
            }

            DBStatusLabel.Text = $"找到 {results.Count} 条结果";

            var sorted = results.OrderBy(v => v.Code ?? "").ToList();
            foreach (var video in sorted)
            {
                var card = CreateDBResultCard(video);
                DBResultPanel.Controls.Add(card);
            }
        }
        catch (Exception ex)
        {
            DBStatusLabel.Text = $"搜索出错: {ex.Message}";
        }
        finally
        {
            DBSearchBtn.Enabled = true;
        }
    }

    private Panel CreateDBResultCard(VideoResult video)
    {
        var card = new Panel
        {
            Width = DBResultPanel.Width - 30,
            Height = 420,
            Margin = new Padding(5, 5, 5, 0),
            BackColor = Color.FromArgb(250, 250, 250),
            BorderStyle = BorderStyle.FixedSingle,
            Tag = video
        };

        int picHeight = card.Height - 20;
        int picWidth = (int)(picHeight * 16.0 / 9.0);
        if (!string.IsNullOrEmpty(video.CoverImage))
        {
            var pic = new PictureBox
            {
                Size = new Size(picWidth, picHeight),
                Location = new Point(8, 10),
                SizeMode = PictureBoxSizeMode.Zoom,
                BackColor = Color.LightGray
            };
            card.Controls.Add(pic);
            _ = LoadDBCoverAsync(pic, video.CoverImage);
        }

        int textLeft = string.IsNullOrEmpty(video.CoverImage) ? 15 : picWidth + 24;
        int textWidth = card.Width - textLeft - 15;

        int y = 10;

        if (!string.IsNullOrEmpty(video.Code))
        {
            var codeLabel = new Label
            {
                Text = video.Code,
                Font = new Font("Microsoft YaHei UI", 18F, FontStyle.Bold),
                ForeColor = Color.FromArgb(0, 100, 200),
                AutoSize = true,
                Location = new Point(textLeft, y),
                MaximumSize = new Size(textWidth, 0)
            };
            card.Controls.Add(codeLabel);
            y += codeLabel.PreferredHeight + 8;
        }

        if (!string.IsNullOrEmpty(video.Title))
        {
            var titleLabel = new Label
            {
                Text = video.Title,
                Font = new Font("Microsoft YaHei UI", 12F),
                ForeColor = Color.FromArgb(50, 50, 50),
                AutoSize = true,
                Location = new Point(textLeft, y),
                MaximumSize = new Size(textWidth, 0)
            };
            card.Controls.Add(titleLabel);
            y += titleLabel.PreferredHeight + 8;
        }

        if (video.Actors != null && video.Actors.Count > 0)
        {
            var actorsLabel = new Label
            {
                Text = "演员: " + string.Join(", ", video.Actors),
                Font = new Font("Microsoft YaHei UI", 11F),
                ForeColor = Color.FromArgb(180, 60, 60),
                AutoSize = true,
                Location = new Point(textLeft, y),
                MaximumSize = new Size(textWidth, 0)
            };
            card.Controls.Add(actorsLabel);
            y += actorsLabel.PreferredHeight + 8;
        }

        if (video.ReleaseDate.HasValue)
        {
            var yearLabel = new Label
            {
                Text = "年份: " + video.ReleaseDate.Value.ToString("yyyy-MM-dd"),
                Font = new Font("Microsoft YaHei UI", 11F),
                ForeColor = Color.FromArgb(60, 120, 60),
                AutoSize = true,
                Location = new Point(textLeft, y),
                MaximumSize = new Size(textWidth, 0)
            };
            card.Controls.Add(yearLabel);
            y += yearLabel.PreferredHeight + 8;
        }

        var metaParts = new List<string>();
        if (!string.IsNullOrEmpty(video.Director))
            metaParts.Add("导演: " + video.Director);
        if (!string.IsNullOrEmpty(video.Publisher))
            metaParts.Add("厂牌: " + video.Publisher);
        if (video.AvLength.HasValue)
            metaParts.Add("时长: " + video.AvLength + " min");

        if (metaParts.Count > 0)
        {
            var metaLabel = new Label
            {
                Text = string.Join("  |  ", metaParts),
                Font = new Font("Microsoft YaHei UI", 10F),
                ForeColor = Color.FromArgb(120, 120, 120),
                AutoSize = true,
                Location = new Point(textLeft, y),
                MaximumSize = new Size(textWidth, 0)
            };
            card.Controls.Add(metaLabel);
            y += metaLabel.PreferredHeight + 8;
        }

        if (!string.IsNullOrEmpty(video.Url))
        {
            var urlLabel = new Label
            {
                Text = video.Url,
                Font = new Font("Microsoft YaHei UI", 9F),
                ForeColor = Color.FromArgb(100, 100, 180),
                AutoSize = true,
                Location = new Point(textLeft, y),
                MaximumSize = new Size(textWidth, 0)
            };
            card.Controls.Add(urlLabel);
            y += urlLabel.PreferredHeight + 8;
        }

        if (!string.IsNullOrEmpty(video.Infos))
        {
            var infosLabel = new Label
            {
                Text = video.Infos,
                Font = new Font("Microsoft YaHei UI", 9.5F),
                ForeColor = Color.FromArgb(110, 110, 110),
                AutoSize = true,
                Location = new Point(textLeft, y),
                MaximumSize = new Size(textWidth, 0)
            };
            card.Controls.Add(infosLabel);
        }

        var refreshBtn = new Button
        {
            Text = "刷新",
            Size = new Size(60, 28),
            Location = new Point(card.Width - 72, 8),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(230, 240, 250),
            Font = new Font("Microsoft YaHei UI", 9F),
            Tag = video
        };
        refreshBtn.FlatAppearance.BorderColor = Color.FromArgb(180, 200, 220);
        refreshBtn.Click += async (s, ev) => await DBRefreshCardAsync(card, refreshBtn, video);
        card.Controls.Add(refreshBtn);

        // 「喜爱」开关（按规范化番号存储）
        var favBtn = new Button
        {
            Text = IsFavoriteCode(video.Code) ? "♥ 已喜爱" : "♡ 喜爱",
            Size = new Size(84, 28),
            Location = new Point(card.Width - 162, 8),
            FlatStyle = FlatStyle.Flat,
            BackColor = IsFavoriteCode(video.Code) ? Color.FromArgb(255, 232, 232) : Color.FromArgb(245, 245, 245),
            ForeColor = IsFavoriteCode(video.Code) ? Color.FromArgb(200, 40, 40) : Color.FromArgb(90, 90, 90),
            Font = new Font("Microsoft YaHei UI", 9F),
            Tag = video
        };
        favBtn.FlatAppearance.BorderColor = Color.FromArgb(220, 200, 200);
        favBtn.Click += async (s, ev) =>
        {
            if (string.IsNullOrWhiteSpace(video.Code)) return;
            favBtn.Enabled = false;
            try
            {
                var fav = await ToggleFavoriteCodeAsync(video.Code);
                favBtn.Text = fav ? "♥ 已喜爱" : "♡ 喜爱";
                favBtn.BackColor = fav ? Color.FromArgb(255, 232, 232) : Color.FromArgb(245, 245, 245);
                favBtn.ForeColor = fav ? Color.FromArgb(200, 40, 40) : Color.FromArgb(90, 90, 90);
            }
            finally { favBtn.Enabled = true; }
        };
        card.Controls.Add(favBtn);

        return card;
    }

    private async Task DBRefreshCardAsync(Panel card, Button refreshBtn, VideoResult video)
    {
        refreshBtn.Enabled = false;
        refreshBtn.Text = "刷新中";
        refreshBtn.BackColor = UiTheme.AccentDark;

        try
        {
            var newCoverUrl = await Backend.RefreshCoverFromJavBusAsync(video);

            if (newCoverUrl != null)
            {
                video.CoverImage = newCoverUrl;
                var index = DBResultPanel.Controls.GetChildIndex(card);
                DBResultPanel.Controls.RemoveAt(index);
                var newCard = CreateDBResultCard(video);
                DBResultPanel.Controls.Add(newCard);
                DBResultPanel.Controls.SetChildIndex(newCard, index);
                MessageBox.Show($"{video.Code} 封面已从 JavBus 更新", "刷新成功", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            else
            {
                MessageBox.Show($"未在 JavBus 上找到 {video.Code} 的封面", "刷新失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                refreshBtn.Enabled = true;
                refreshBtn.Text = "刷新";
                refreshBtn.BackColor = UiTheme.Card;
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show($"刷新封面失败: {ex.Message}", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
            refreshBtn.Enabled = true;
            refreshBtn.Text = "刷新";
            refreshBtn.BackColor = UiTheme.Card;
        }
    }

    private int _dbResultPanelLastWidth = -1;

    private async Task LoadDBCoverAsync(PictureBox pic, string url)
    {
        try
        {
            var img = await CoverCache.GetAsync(url);
            if (img == null) return;

            if (!pic.IsDisposed)
            {
                pic.Image?.Dispose();
                pic.Image = img;
            }
            else
            {
                img.Dispose();
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[LoadDBCoverAsync] Failed for {url}: {ex.Message}");
        }
    }

    private void DBResultPanel_Resize(object sender, EventArgs e)
    {
        var cardWidth = DBResultPanel.Width - 30;
        if (cardWidth == _dbResultPanelLastWidth) return;
        _dbResultPanelLastWidth = cardWidth;

        foreach (Control c in DBResultPanel.Controls)
        {
            c.Width = cardWidth;
        }
    }
}
