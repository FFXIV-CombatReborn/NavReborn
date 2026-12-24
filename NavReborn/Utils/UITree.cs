using Dalamud.Bindings.ImGui;
using System;

namespace NavReborn.Utils;

public class UITree
{
	private uint _selectedId;

	public struct NodeRaii(bool selected, bool opened, bool hovered, bool realOpened) : IDisposable
	{
		public bool Selected { get; init; } = selected;
		public bool Opened { get; init; } = opened;
		public bool Hovered { get; init; } = hovered;
		private bool _disposed;
		private readonly bool _realOpened = realOpened;

		public readonly bool SelectedOrHovered => Selected || Hovered;

		public void Dispose()
		{
			if (_disposed)
			{
				return;
			}

			if (_realOpened)
			{
				ImGui.TreePop();
			}

			ImGui.PopID();
			_disposed = true;
		}
	}

	public NodeRaii Node(string text, bool leaf = false, uint color = 0xffffffff)
	{
		var id = ImGui.GetID(text);
		var flags = ImGuiTreeNodeFlags.None;
		if (id == _selectedId)
		{
			flags |= ImGuiTreeNodeFlags.Selected;
		}

		if (leaf)
		{
			flags |= ImGuiTreeNodeFlags.Leaf;
		}

		ImGui.PushID((int)id);
		ImGui.PushStyleColor(ImGuiCol.Text, color);
		var open = ImGui.TreeNodeEx(text, flags);
		ImGui.PopStyleColor();
		if (ImGui.IsItemClicked(ImGuiMouseButton.Left))
		{
			_selectedId = id;
		}

		if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
		{
			ImGui.SetClipboardText(text);
		}

		return new(id == _selectedId, open && !leaf, ImGui.IsItemHovered(), open);
	}

	public NodeRaii LeafNode(string text, uint color = 0xffffffff)
	{
		var n = Node(text, true, color);
		n.Dispose();
		return n;
	}
}
