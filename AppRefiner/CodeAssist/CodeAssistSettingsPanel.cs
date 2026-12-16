namespace AppRefiner.CodeAssist
{
    /// <summary>Code assist's settings (agent, custom command, references, MCP tools), saved as they change.</summary>
    public sealed class CodeAssistSettingsPanel : UserControl
    {
        private readonly ComboBox agentCombo = new();
        private readonly TextBox commandText = new();
        private readonly CheckBox referencesCheck = new();
        private readonly CheckBox mcpCheck = new();

        public CodeAssistSettingsPanel()
        {
            SuspendLayout();
            Size = new Size(526, 156);

            var agentLabel = new Label { AutoSize = true, Location = new Point(0, 4), Text = "Coding agent:" };
            agentCombo.DropDownStyle = ComboBoxStyle.DropDownList;
            agentCombo.Location = new Point(110, 0);
            agentCombo.Size = new Size(240, 23);

            var commandLabel = new Label { AutoSize = true, Location = new Point(0, 34), Text = "Custom command:" };
            commandText.Location = new Point(110, 30);
            commandText.Size = new Size(416, 23);
            commandText.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            var help = new Label
            {
                ForeColor = SystemColors.GrayText,
                Location = new Point(110, 58),
                Size = new Size(416, 45),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                Text = "Opened on the session folder by \"Code Assist: Start Session\". A custom command runs in a command prompt in that folder; {folder} is replaced with its path.",
            };

            referencesCheck.AutoSize = true;
            referencesCheck.Location = new Point(0, 108);
            referencesCheck.Text = "Load every definition the project uses into .refs/ when a session starts (slower)";
            referencesCheck.UseVisualStyleBackColor = true;

            mcpCheck.AutoSize = true;
            mcpCheck.Location = new Point(0, 133);
            mcpCheck.Text = "Give the coding agent AppRefiner's tools (.mcp.json in the session folder)";
            mcpCheck.UseVisualStyleBackColor = true;

            Controls.AddRange(new Control[] { agentLabel, agentCombo, commandLabel, commandText, help, referencesCheck, mcpCheck });
            ResumeLayout(false);
            PerformLayout();

            foreach (var (_, name) in AgentLauncher.Choices) agentCombo.Items.Add(name);
            var agent = AgentLauncher.FromSettings();
            agentCombo.SelectedIndex = Math.Max(0, AgentLauncher.Choices.ToList().FindIndex(c => c.Agent == agent));
            commandText.Text = CodeAssistSettings.CustomCommand;
            commandText.Enabled = agent == CodingAgent.Custom;
            referencesCheck.Checked = CodeAssistSettings.LoadReferences;
            mcpCheck.Checked = CodeAssistSettings.Mcp;

            agentCombo.SelectedIndexChanged += (s, e) =>
            {
                int index = agentCombo.SelectedIndex;
                if (index < 0 || index >= AgentLauncher.Choices.Count) return;
                var chosen = AgentLauncher.Choices[index].Agent;
                commandText.Enabled = chosen == CodingAgent.Custom;
                if (CodeAssistSettings.Agent != chosen.ToString()) CodeAssistSettings.Agent = chosen.ToString();
            };
            commandText.Leave += (s, e) =>
            {
                string command = commandText.Text.Trim();
                if (CodeAssistSettings.CustomCommand != command) CodeAssistSettings.CustomCommand = command;
            };
            referencesCheck.CheckedChanged += (s, e) =>
            {
                if (CodeAssistSettings.LoadReferences != referencesCheck.Checked) CodeAssistSettings.LoadReferences = referencesCheck.Checked;
            };
            mcpCheck.CheckedChanged += (s, e) =>
            {
                if (CodeAssistSettings.Mcp != mcpCheck.Checked) CodeAssistSettings.Mcp = mcpCheck.Checked;
            };
        }
    }
}
