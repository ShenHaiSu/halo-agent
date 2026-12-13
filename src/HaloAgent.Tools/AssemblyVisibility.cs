using System.Runtime.CompilerServices;

// Stage 5.2/5.3：工具框架层与 BuiltIn 整族迁入本程序集后，原先由宿主程序集 InternalsVisibleTo
// 暴露给单测的 internal 构件（BackupStore 配额/索引、PendingOverwriteStore 等）改由本程序集暴露。
// 宿主消费的少数成员已按调用面升为 public，本程序集不反向声明任何宿主友元（D5）。
[assembly: InternalsVisibleTo("HaloAgent.Tests")]
[assembly: InternalsVisibleTo("HaloAgent.Tools.Tests")]
