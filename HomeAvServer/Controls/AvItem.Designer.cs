namespace HomeAvServer.Controls
{
    partial class AvItem
    {
        /// <summary> 
        /// 必需的设计器变量。
        /// </summary>
        private System.ComponentModel.IContainer components = null;

        /// <summary> 
        /// 清理所有正在使用的资源。
        /// </summary>
        /// <param name="disposing">如果应释放托管资源，为 true；否则为 false。</param>
        protected override void Dispose(bool disposing)
        {
            if (disposing && (components != null))
            {
                components.Dispose();
            }
            base.Dispose(disposing);
        }

        #region 组件设计器生成的代码

        /// <summary> 
        /// 设计器支持所需的方法 - 不要修改
        /// 使用代码编辑器修改此方法的内容。
        /// </summary>
        private void InitializeComponent()
        {
            this.AvItemBottomPanel = new System.Windows.Forms.Panel();
            this.AvItemLabel = new System.Windows.Forms.Label();
            this.AvItemMainPanel = new System.Windows.Forms.Panel();
            this.AvItemPictureBox = new System.Windows.Forms.PictureBox();
            this.AvItemBottomPanel.SuspendLayout();
            this.AvItemMainPanel.SuspendLayout();
            ((System.ComponentModel.ISupportInitialize)(this.AvItemPictureBox)).BeginInit();
            this.SuspendLayout();
            // 
            // AvItemBottomPanel
            // 
            this.AvItemBottomPanel.Controls.Add(this.AvItemLabel);
            this.AvItemBottomPanel.Dock = System.Windows.Forms.DockStyle.Bottom;
            this.AvItemBottomPanel.Location = new System.Drawing.Point(0, 310);
            this.AvItemBottomPanel.Name = "AvItemBottomPanel";
            this.AvItemBottomPanel.Size = new System.Drawing.Size(412, 52);
            this.AvItemBottomPanel.TabIndex = 0;
            // 
            // AvItemLabel
            // 
            this.AvItemLabel.AutoSize = true;
            this.AvItemLabel.Location = new System.Drawing.Point(3, 15);
            this.AvItemLabel.Name = "AvItemLabel";
            this.AvItemLabel.Size = new System.Drawing.Size(63, 24);
            this.AvItemLabel.TabIndex = 0;
            this.AvItemLabel.Text = "label1";
            // 
            // AvItemMainPanel
            // 
            this.AvItemMainPanel.Controls.Add(this.AvItemPictureBox);
            this.AvItemMainPanel.Dock = System.Windows.Forms.DockStyle.Fill;
            this.AvItemMainPanel.Location = new System.Drawing.Point(0, 0);
            this.AvItemMainPanel.Name = "AvItemMainPanel";
            this.AvItemMainPanel.Size = new System.Drawing.Size(412, 310);
            this.AvItemMainPanel.TabIndex = 1;
            // 
            // AvItemPictureBox
            // 
            this.AvItemPictureBox.Dock = System.Windows.Forms.DockStyle.Fill;
            this.AvItemPictureBox.Location = new System.Drawing.Point(0, 0);
            this.AvItemPictureBox.Name = "AvItemPictureBox";
            this.AvItemPictureBox.Size = new System.Drawing.Size(412, 310);
            this.AvItemPictureBox.SizeMode = System.Windows.Forms.PictureBoxSizeMode.StretchImage;
            this.AvItemPictureBox.TabIndex = 0;
            this.AvItemPictureBox.TabStop = false;
            this.AvItemPictureBox.Click += new System.EventHandler(this.AvItemPictureBox_Click);
            // 
            // AvItem
            // 
            this.AutoScaleDimensions = new System.Drawing.SizeF(11F, 24F);
            this.AutoScaleMode = System.Windows.Forms.AutoScaleMode.Font;
            this.Controls.Add(this.AvItemMainPanel);
            this.Controls.Add(this.AvItemBottomPanel);
            this.Name = "AvItem";
            this.Size = new System.Drawing.Size(412, 362);
            this.Load += new System.EventHandler(this.AvItem_Load_1);
            this.AvItemBottomPanel.ResumeLayout(false);
            this.AvItemBottomPanel.PerformLayout();
            this.AvItemMainPanel.ResumeLayout(false);
            ((System.ComponentModel.ISupportInitialize)(this.AvItemPictureBox)).EndInit();
            this.ResumeLayout(false);

        }

        #endregion

        private Panel AvItemBottomPanel;
        private Label AvItemLabel;
        private Panel AvItemMainPanel;
        private PictureBox AvItemPictureBox;
    }
}
