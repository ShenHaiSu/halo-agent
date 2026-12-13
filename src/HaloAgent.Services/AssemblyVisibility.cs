using System.Runtime.CompilerServices;

// Stage 6 Step 1：HistoryAnchorProjector / SessionDeletionTree / SessionOperationCoordinator /
// WorkspaceLifecycleGate 等族的 internal 测试钩子随文件迁入本程序集，原先由宿主程序集
// InternalsVisibleTo 暴露给单测，改由本程序集暴露。宿主消费的少量成员已按调用面升为 public，
// 本程序集不反向声明任何宿主友元（D5）。
[assembly: InternalsVisibleTo("HaloAgent.Tests")]
