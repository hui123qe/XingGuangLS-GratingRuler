# 光栅尺测试台

基于 .NET 8 的 WPF 桌面工程，目标架构为 x64。打开 `GratingRuler.sln`，启动项目为 `GratingRuler`。没有第三方 NuGet 依赖；ACS 设备封装直接引用本机 Runtime Kit 的 .NET 8 SDK。

## 构建

主程序和离线检查项目都以 `net8.0-windows` 为目标框架。构建需要 Windows、.NET SDK 8.0.100 或更高版本，以及下文列出的 ACS x64 运行库。运行程序需要 .NET 8 Desktop Runtime。

根目录的 `global.json` 使用 `latestMajor`，让 `dotnet` 从已安装的正式版 SDK 中选择满足最低版本要求的最高版本。只安装 .NET 8 SDK 时可直接构建，同时安装 SDK 8 和 10 时会选用 SDK 10。较新的 SDK 首次还原时可能需要从 NuGet 下载 .NET 8 引用包。

若提示无法解析 SDK，请在解决方案目录运行 `dotnet --list-sdks` 查看已安装的 SDK，再运行 `dotnet --version` 确认实际选用的版本。仅安装 Desktop Runtime 的电脑还需要安装 SDK。更新 `global.json` 后重新打开解决方案。

```powershell
dotnet build .\GratingRuler.sln -c Debug
```

输出：`GratingRuler/bin/Debug/net8.0-windows/GratingRuler.exe`。

### VS Code 启动

VS Code 的 C# Dev Kit 有独立的 SDK 要求。例如 11.12.10 版需要 .NET 10 SDK 10.0.400 或更高的 10.0 版本，或 .NET 11 SDK 11.0.100 及以上版本。若命令行构建成功但扩展仍提示 SDK 版本过低，请检查扩展要求并执行 `Developer: Reload Window`。

F5 / Ctrl+F5 的预启动任务按“正常关闭旧实例 → 编译 → 启动”执行。关闭脚本 `.vscode/close-grating-ruler.ps1` 只匹配当前项目 `bin` 下的应用进程（含使用绝对 DLL 路径启动的 dotnet 进程），等待最多 30 秒，让应用完成停止和断开连接；无法关闭或超时时任务失败，请处理程序提示或结束旧调试后重试。Ctrl+Shift+B 仍只编译，不关闭进程。

在 VS Code 中打开包含 `GratingRuler.sln` 的根目录。按 `Ctrl+Shift+D` 打开“运行和调试”，选择“光栅尺测试台”，点击绿色三角或按 `F5`；每次启动前会自动编译。`Ctrl+F5` 用于不调试启动，`Ctrl+Shift+B` 仅编译。配置位于 `.vscode/launch.json` 和 `.vscode/tasks.json`，需要 Microsoft C# 扩展。CMake Tools 的启动按钮不用于此 WPF 工程。

## 当前实现

- 五个页面切换、常驻设备状态栏、软件快速停止入口和版本时间栏。
- 工作台提供整机启动/停止/复位、就绪条件提示、当前步骤和最近 200 条执行事件。步骤表以“说明”显示每个测试项的状态。执行中或顺利完成显示“正常”，出现错误时显示具体原因，其他状态显示“待执行”“已跳过”或“已停止”。“正常”仅表示执行过程正常，不代表测量合格。二维平台始终并排显示 X、Y 两轴位置，单位为 mm。未运动的轴保留当前位置，实机缺少对应轴反馈时显示 `--`。
- TestPlan 页统一设置计划名称、被测类型、设备编号和批次；TestItem 按计划被测对象筛选任务；速度与加速度测试适用于所有非 IO 类型，自动指定高速台，其他任务自动指定常规台；测试台只读显示。
- 动态往返采集使用触发间隔，不配置采样率；Z 相及 IO 测试提供采样／采集频率；静态噪声提供到位后的稳定时长及上电／断电状态配置。
- 动态 Rz 提供测试前 Z、Rx、Ry 姿态及独立的 Rz 角度轨迹参数，仍为待定任务，不允许锁定。
- 速度与加速度测试提供测量轴、基准数据来源、时间修正、过渡剔除及分阶段误差限值；基准选择位置计算时展开差分和平滑窗口。被测端固定为传感器自身计算输出。这里只保存分析配置，尚未执行数据计算或阶段识别。
- 支持格式校验、参数锁定及解锁；按被测类型和项目保留本次会话中的输入，保存时包含计划信息及已确认的 TestItem；未确认的弹窗草稿和其他项目输入缓存不持久化。恢复时重新推导测试台。
- TestPlan 页的“编辑流程”区域使用圆圈与箭头展示顺序流程，添加和双击编辑均使用独立配置弹窗，确认后才更新节点，取消不改变原配置：每步独立保存测试项目、Z/Rx/Ry/Rz 准备姿态、稳定时长及运动/采集/分析参数；支持插入、载入编辑、更新、删除、启用/禁用和上下移动。动态 Rz 待定项目暂不允许加入流程。被测类型、设备编号和批次统一属于 TestPlan，不再复制到每个 TestItem；同一计划仍不能混用常规台和高速台。已有 TestItem 时固定被测类型，设备编号和批次可在运行前统一修改。
- “保存”将当前测试计划写为一条独立的 JSON 配置记录。同名计划可以多次保存。文件保存在 `%LOCALAPPDATA%\GratingRuler\TestPlans`，每个测试项独立保存测量基准。保存不会自动锁定，加载不会启动设备。
- “预览下一步”仅核对步骤顺序和姿态，不执行运动或采集，不记录真实完成状态。流程修改后预览重置；真实暂停、步内断点及换姿态续测尚未实现。
- 实验记录查询条件、日期范围检查和清除；当前/历史报警表。
- 表格虚拟化、按钮键盘焦点、表单关联标签和空数据占位。

已接通流程编辑 → 参数快照 → 顺序执行 → 工作台反馈。是否仿真、ACS IP 和端口统一从 `device-settings.json` 读取，界面不提供切换或连接参数输入。真实设备模式在窗口加载后自动连接，退出时断开；维护页支持轴映射、状态读取、使能/去使能，刷新轴状态可在未连接时重试配置的连接；软件快速停止使用 ACS Kill，普通停止使用 Halt。安全监控独立于计划执行，按文件中的输入映射读取安全回路、门锁、光幕和 ACS 轴故障。测量设备、数据存储和报警服务尚未接入，不虚构测量结果；缺少安全映射或必要测量设备时真实测试不会放行。

仿真曲线保留在本次运行内存中，记录查询、导出和会话持久化尚未接入。参数锁定只表示界面草稿通过基本校验，实机条件需要另行核验。

## 平台位置与测量曲线

工作台上方的 X、Y 位置来自平台自身的编码器。设备监控从初始化后持续读取两轴位置，空闲、移动、停顿和测量期间都沿用同一路径。实机从 ACS 的 `GetFPosition` 读取，周期由 `MonitorIntervalMs` 配置。未连接或缺少有效反馈时显示 `--`。

离线时，X、Y 各有独立的运动源，每约 33 ms 读取一次当前位置。普通移动和往返扫描使用相同的线性运动模型，按距离和速度计算行程时间，界面约以 25 倍速回放，每段回放时间限制在 150–1500 ms。中途停止会保留最后到达的位置。采集卡观察同一段位移，按虚拟时间或 CH1 触发锁存。采集批次、曲线刷新和切换历史曲线都不会改写平台位置。

### 查看仿真曲线

1. 保持 `GratingRuler/device-settings.json` 中的 `IsSimulation` 为 `true`。在“测试计划”选择光栅尺并填写设备编号。为每个测试项选择“基准尺”或“激光干涉仪”，同一计划可使用不同基准。
2. 回到“测试工作台”，点击“整机复位”。设备状态显示“空闲”和“启动条件已满足”后点击“启动测试计划”。工作台跟随执行步骤，完成后可点选表格中的步骤回看。重新启动或编辑步骤会清空图表。
3. 曲线标题和设备状态栏显示当前测试项的基准。横轴取所选基准位移（mm），基准尺使用 CH2 的 `ReferenceMm`，激光干涉仪使用 CH3 的 `LaserMm`。纵轴偏差（μm）为 `(DutMm - ReferencePositionMm) * 1000`。平台 X、Y 位置仅供观察。
4. 每次往返分别绘制去程实线和回程虚线，图例按循环次数分组。去程从计划起点出发，回程从终点返回，两个方向各自保留换向处的测量点，换向处不连线。T03 只绘制单程。

| 测试项 | 采集方式 | 图表刷新 |
| --- | --- | --- |
| T01-S 静态往返、T03 单向静态 | 逐点移动并等待稳定，定时采集指定样本数，默认 10 kHz | 每个停顿点显示一次均值，保留行程终点 |
| T01-D 动态往返 | CH1 无噪声坐标跨越触发点时同步锁存三路。正反向分别从首点外侧启动，终点不在网格上时不补点 | 每次完整往返同时更新两条曲线，中断的往返保留已读数据和中断状态，不绘制本轮曲线 |

例如 0 到 10 mm、触发间隔 0.01 mm 时，动态去回程各 1001 帧，图表每个往返增加 2002 点。后台每批最多读 1024 帧，密集往返按区间保留偏差极值及首尾、换向点，绘图最多用 4096 点。原始动态测量点保留在当前执行结果中。

仿真工作台采用分段线性位移。三路依次模拟光栅尺（+5 ppm，读数噪声 ±0.01 μm）、基准尺（+1 ppm）和干涉仪（虚拟位移）。工作台只在光栅尺锁存读数中叠加随位置变化的周期波动、轮次差异和方向偏移（去程 +0.032 μm、回程 −0.032 μm、单程为零）。静态取均值后仍可见位置波动。上述参数只用于离线演示，不改变 PEG 触发和平台位置。界面缩时与采样时钟分离。其他设备、基准和项目仅保留原有动作与未接入提示。仿真不使用 ACS PEG，不验证硬件精度，不产生合格判定。

执行 `dotnet run --project checks/WorkflowExecutionChecks` 可离线检查采集卡、流程和工作台。附加 `-- --preview` 可在检查程序输出目录获得静态和动态工作台截图。

## 界面调整

配置流程：点击“添加步骤”打开配置弹窗，填写步骤名称、测试对象、项目、准备姿态和参数，点击“确认配置”后生成圆形节点。单击选择节点，双击或点击“编辑步骤”重新配置；新节点插入在所选节点后，可用前移、后移调整顺序。主界面显示项目、姿态和行程摘要，步骤较多时可横向滚动。最后点击“保存流程”。每步的起止位置均为显式配置，不自动衔接。

在原方案基础上去掉顶栏副标题、装饰性信息和大块引导文案。页面采用标准表单、紧凑分组和表格；每个状态只在有用的位置显示。右栏收为 260 DIP，给业务区留出空间。原 SVG 保留为早期设计参考，以工程 XAML 为当前实现。

## 代码位置

| 路径 | 职责 |
| --- | --- |
| `GratingRuler/App.xaml.cs` | 创建并注入主 ViewModel，管理窗口生命周期 |
| `GratingRuler/Views/MainWindow.xaml` | 主窗口布局、导航与页面模板 |
| `GratingRuler/Views/Pages` | 五个业务页面 |
| `GratingRuler/Views/Controls` | 设备状态栏、按采集类型切换的记录表 |
| `GratingRuler/ViewModels` | 页面状态、参数联动、配置记录选择与命令 |
| `GratingRuler/Models` | 任务目录、参数字段、记录类型 |
| `GratingRuler/Resources` | 共享颜色与控件样式 |
| `GratingRuler/Infrastructure` | 配置文件读写、通知基类、命令与空态转换器 |
| `GratingRuler/Devices/Acs/AcsController.cs` | ACS 连接、基础运动、状态、IO、变量、Buffer 与原始 SDK 访问 |
| `GratingRuler/Devices/MockMotionSource.cs` | 独立单轴运动与编码器位置，X、Y 各使用一个实例 |
| `GratingRuler/Devices/Acquisition` | 三路采集卡接口、Mock 和 FIFO |
| `GratingRuler/Execution/SimulatedEncoderAcquisition.cs` | 定时点测和往返位置触发、批量读取、停止收尾 |
| `GratingRuler/Execution/MeasurementCapture.cs` | 点位均值、偏差计算和动态曲线抽稀 |
| `GratingRuler/ViewModels/StepExecutionStatus.cs`、`Views/Controls/MeasurementChart.cs` | 按步骤和循环组织曲线，绘制坐标与图例 |
| `GratingRuler/Execution` | 从流程步骤生成运动参数快照，执行姿态准备、点位扫描与往返，处理中止收尾 |
| `GratingRuler/ViewModels/ExecutionViewModel.cs` | 向整机发送请求，显示状态、进度、结果和事件，不写入控制状态 |
| `checks/WorkflowExecutionChecks` | 不连接设备的执行链路检查程序，无额外 NuGet 依赖 |

View 的 code-behind 负责初始化组件及配置弹窗交互；参数校验和节点提交在 ViewModel 中，设备逻辑不在界面中实现。ACS 封装不依赖 WPF 或流程模型，未引入泛化服务框架。

## 整机状态与执行控制

工作台和设备状态栏共用同一份整机快照。默认自动模式。首次启动测试计划前需人工执行“整机复位”。正常完成并停稳后可直接再次启动，点击“停止测试计划”中断后需重新复位。

| 整机状态 | 进入条件 | 后续操作 |
| --- | --- | --- |
| 已停止 `Stopped` | 程序启动、普通停止完成或轴配置变化使初始化失效 | 确认反馈有效且设备停稳后可人工复位 |
| 复位中 `Resetting` | 从已停止或故障状态受理复位 | 顺序执行配置动作，终检通过后进入空闲。失败进入故障 |
| 空闲 `Idle` | 复位成功，或正常执行完成且已停稳 | 自动模式下检查公共许可与计划入口。手动模式下可执行符合条件的维护操作 |
| 运行中 `Running` | 测试计划或手动操作已受理 | 正常结束并停稳后回到空闲。普通停止进入停止中 |
| 停止中 `Stopping` | 普通停止中断计划、复位或手动操作 | 等待执行退出、停止回执和最新停稳反馈。三者通过后进入已停止，原故障仍锁存时回到故障 |
| 故障 `Fault` | 急停、执行异常、运行联锁失效、停止失败或超时 | 排除原因、确认执行退出和停稳后人工复位。复位终检通过才解除锁存 |

- `StopConfirmed` 依赖有效反馈，初始值为假。`InitValid` 表示初始化有效。普通停止和故障都会使其失效。
- `Ready` 汇总公共条件。空闲时仍需检查连接、联锁、参与轴、停稳及资源占用。`CanStart` 还要求自动模式和有效计划。执行端拒绝启动时保留空闲并返回原因。
- 工作台的启动、停止、整机复位可点击查看未满足的条件。提示可手动关闭，6 秒后自动消失，提示期间仍可停止。维护页按实际许可启用按钮。
- 顶部“急停”可在任意整机状态下请求软件快速停止并锁存故障。停稳或故障原因消失后仍需人工复位。复位不会自动启动或续跑。测试计划页的“重置”只解除编辑锁定。
- 手动使能和去使能与计划、复位互斥。运行、复位、设备操作、停止清理及关闭期间禁止切换模式。模式切换不清故障，也不发设备指令。

### 代码分工与复位配置

- `Execution/IMachineController.cs` 定义命令及快照。带 `CommandMeta` 的调用返回命令编号、受理结果、拒绝原因及操作编号。通过 `GetSnapshot()` 或 `Subscribe(...)` 跟踪后续进度与完成状态。订阅默认重放最新快照，释放订阅即可停止接收。
- `MachineController` 串行受理命令，在锁外等待执行和设备反馈，按操作编号过滤过期回调。`MachineStateMachine` 管理六种状态和故障锁存，`ConditionManager` 校验反馈代次和运行条件，`ModeManager` 管理手动与自动模式。
- `ResetTask.cs` 提供复位定义和注册表。装配时通过 `SystemTaskRegistry.Register` 注册一次 `ResetDefinition`，再调用 `SealConfiguration()` 固定顺序。每次人工复位使用独立执行实例。停止直接作用于当前实例，使用独立的停止令牌并跳过后续步骤。
- 默认复位只执行前置检查和最终核验，重新读取连接、安全条件、故障和停稳反馈。清报警、设备初始化、回零、恢复输出等可选步骤需由接入方提供执行、反馈核验和停止方法。默认配置不会使能、回零、清除驱动报警或改写输出。
- `TestPlanEditor` 管理编辑和保存，`TestPlanSnapshot` 校验并复制配置，`TestPlanRunner` 持有计划并调度启用项。`TestItemExecution` 逐项等待 `TestActionExecutor` 反馈。禁用项标记为跳过，中断后的后续项保留待执行。判定不合格仍可继续下一项，执行故障会中断计划。仿真保留未判定。
- `SafetyMonitor` 独立轮询，实机默认周期 200 ms，单次读取超过 5 秒上报故障。空闲时门锁断开会撤销启动许可，运行时必要连接或联锁失效会中断执行。停止超时默认 15 秒，未确认停稳时保留连接与配置，允许刷新反馈并重试停止。退出前等待在途 SDK 调用返回。

## 流程执行与 UI 使用

### 保存和加载测试计划

1. 在“测试计划”填写计划信息，添加测试项并将配置应用到流程。点击“保存”后，页面下方显示保存时间。每次保存都新建文件，文件名包含时间、计划名称和唯一后缀。
2. 点击“加载”打开独立的“加载测试计划”弹窗，编辑区保留在原位。记录按保存时间从新到旧排列，可按计划名称、设备编号或批次筛选，点击“刷新”重新读取目录。
3. 双击记录，或选中后按 Enter 或点击“加载所选记录”。成功后弹窗关闭，所选计划替换当前内容，恢复步骤顺序、启用状态和参数，并同步到工作台。需要保留修改时请先保存。按 Esc、点击“取消”或关闭弹窗均保留当前计划。

每个文件保存计划配置和保存时间，不含运行结果、工作台实时位置或 ACS 连接设置。加载列表会跳过无法读取的文件并提示数量。加载失败时当前计划保持不变。

### 编辑和启动

界面使用“测试计划”和“测试项”。测试计划区域统一提供保存、加载、重置和确定；重置解除锁定并允许修改，保留计划信息、全部测试项及其参数；确定校验全部测试项并锁定编辑。运行期间不可重置解锁。测试项弹窗通过“应用到流程”提交单项配置。

先在“测试计划”填写计划信息，再在“编辑流程”中添加、排序或加载 TestItem，最后回到“测试工作台”。执行对象是已加入流程的步骤，不是尚未提交的编辑草稿。无需先锁定当前草稿；启动时重新解析运动参数并建立快照，执行期间禁止修改、恢复或重排流程。

连接配置源文件为 `GratingRuler/device-settings.json`，构建和发布会复制到程序目录；运行时只读取程序目录中的文件，重启生效：

```json
{
  "IsSimulation": true,
  "Address": "",
  "Port": 0,
  "MonitorIntervalMs": 200,
  "SafetyInputs": []
}
```

`IsSimulation=true` 是默认配置。仿真使用相同的测试项和动作调度，启动前也需执行“整机复位”。就绪状态仅表示仿真条件满足。仿真不会连接硬件。`IsSimulation=false` 要求填写实际 ACS IP 和 TCP 端口，缺文件、格式错误或无效参数会阻止启动。

`SafetyInputs` 由电气配置填写，每项包含 `Signal`、`Port`、`Bit`、`HealthyLevel` 四个必填字段；`Signal` 分别为 `SafetyCircuit`、`Door`、`LightCurtain`，每种只能配置一次。`Port/Bit` 是 ACS 输入端口/位号，`HealthyLevel` 是实际正常电平。默认数组为空，不猜测信号地址，不将缺失输入视为安全。`MonitorIntervalMs` 范围为 50–1000 ms。

当前 DUT、测量基准和采集驱动未接入，真实模式的必要测量设备条件明确保持未就绪；配置 IP 和安全输入本身不会解除这个门槛。需接入实际设备状态后才能进行真实测试。

真实设备接入后的使用顺序（当前必要测量设备尚未就绪）：

1. 在配置文件中设置 `IsSimulation=false`，填写设备实际 IP、TCP 端口和安全信号映射，重启软件后自动连接 ACS。连接失败时可在维护页刷新轴状态重试。
2. 配置实际 ACS 轴号，核对控制器坐标和单位（直线 mm、旋转 °），选择需要参与准备姿态的 Z/Rx/Ry/Rz 轴。轴号默认留空；不参与的姿态轴需明确取消勾选。
3. 核对姿态速度/加减速度、到位容差、运动超时和步骤行程。表中姿态参数只用于姿态准备，扫描速度/加减速度取自流程步骤；T05 使用步骤内的测量轴，其余任务使用维护页的测试轴。
4. 在故障原因已解除、安全条件正常且设备静止后执行“整机复位”，按需要显式使能已配置轴。启动要求所有参与轴已使能、无故障且静止，不自动回零或使能。
5. 所有必要设备和就绪条件满足后，在工作台点击“启动测试计划”。速度参数初值不代表设备推荐值。轴配置当前仅保留在本次会话中；连接信息保存在配置文件中。

| 任务 | 本轮执行内容 |
| --- | --- |
| 全部支持任务 | 按 Z、Rx、Ry、Rz 顺序执行已勾选的准备姿态，等待姿态稳定 |
| T01-S | 生成包含起止点的点列，正向逐点移动/稳定，再按同一组点反向执行，重复指定次数；两方向均包含端点 |
| T03 | 单向逐点移动/稳定，不自动返回起点 |
| T01-D | 仿真采集时按两个方向分别布防，完成往返后回到起点。未接入采集的组合仅执行往返运动 |
| T02、T05、T07 | 到起点 → 到终点 → 回起点，重复指定次数 |
| T04 | 到固定位置 → 稳定 → 等待配置采集时长；不切换供断电、不读取样本 |
| T06 | 启动前拒绝，仍待联动方案确认 |

实机运动结束后继续检查使能、故障、INPOS 和目标位置容差，共用单次运动超时。真实采集尚未接入。流程正常完成并停稳后整机回到 Idle，人工停止完成后进入 Stopped。“已完成 / 未判定”仅表示流程执行完成。

停止先取消后续动作，再对已接管的真实运动轴发送 Halt（快速停止为 Kill），逐轴确认运动结束。单轴停止失败仍继续尝试停止其他参与轴，整机锁存 Fault 并提示停止未确认，不能重新启动、复位或直接断开。取消无法中断已经进入 SDK 的同步通信调用，响应受通信超时影响。关闭窗口会等待执行中止、设备操作结束并断开连接；停止失败时保留窗口和连接供处理。未运行流程时，停止按钮作用于维护页已配置的轴。

本轮没有接入通用流程引擎、下位运动 Buffer、自动重试或运动结果持久化。现有逐步预览继续用于查看配置，实际执行使用工作台入口。

离线检查覆盖状态转换、命令回执、复位中断、急停锁存、停止超时、旧任务回调、模拟采集、图表与工作台交互。真实模式分支使用内存假设备，WPF 检查只加载控件。可在项目根目录运行以下命令。

```powershell
dotnet run --project .\checks\WorkflowExecutionChecks\WorkflowExecutionChecks.csproj
```

## ACS 底层接口

构建时默认从 `C:\Program Files (x86)\ACS Motion Control\SPiiPlus Runtime Kit\Redist\x64` 引用 `ACS.SPiiPlusNET8.dll`，同时将 `ACSCL_x64.dll` 复制到构建和发布输出。当前核对的托管程序集版本为 `4.20.0.0`，目标为 .NET 8。使用厂商提供的运行库，不重新编译 SDK，不复制 C/C++ 头文件、导入库或整个 Redist 目录。

其他安装位置可以通过 MSBuild 属性指定：

```powershell
dotnet build .\GratingRuler.sln -c Debug -p:AcsSdkDirectory="D:\ACS\Redist\x64"
```

部署环境需要 Windows x64、.NET 8 Desktop Runtime，以及匹配的 ACS Runtime Kit 运行环境。静态导入检查确认 `ACSCL_x64.dll` 依赖 `WIBUCM64.dll`（CodeMeter Runtime），本机位于 `C:\Windows\System32`；该依赖由相应运行环境安装，不从系统目录复制入项目。发布前仍需在目标机器验证依赖加载及通信。

一个 `AcsController` 实例对应一个连接，由应用或设备服务持有；不要每个流程步骤重新连接。构造对象不连接设备。轴号、TCP 端口、变量名、Buffer 号、单位以及执行顺序由调用方指定。

| 能力 | 方法 |
| --- | --- |
| 连接 | `ConnectTcp`、`Disconnect`、`SetCommunicationTimeout`、`Dispose` |
| 基础运动 | `Enable`、`Disable`、`SetVelocity`、`SetAcceleration`、`SetDeceleration`、`SetJerk`、`MoveAbsolute`、`MoveRelative`、`Jog` |
| 停止和状态 | `Halt`、`Kill`、`GetFeedbackPosition`、`GetReferencePosition`、`GetAxisStatus`、`WaitMotionEndAsync` |
| 数字 IO | `ReadInput`、`ReadOutput`、`WriteOutput` |
| 变量 | `ReadInteger/Real`、`WriteInteger/Real`、`ReadIntegers/Reals`、`WriteIntegers/Reals`、整数/实数矩阵读写 |
| 控制器程序 | `LoadBuffer`、`CompileBuffer`、`RunBuffer`、`StopBuffer`、`GetBufferState` |
| 扩展 | `Command`、`Transaction`、`WithNative` |

调用约定：

- 同步方法等待 SDK 调用返回，运动、Buffer 执行完成需要另行等待或查询。同步通信方法应在工作线程调用，避免阻塞 WPF UI。
- 不自动使能、回零、重连或重发运动；断开、释放连接不隐含停止运动或程序。连接已存在时再次连接会报错。关闭失败时保留连接供调用方重试关闭，原始异常不吞掉。
- `IsConnected` 仅表示本对象持有连接，不保证通信仍在线。SDK 错误保留原始 `ACSException` 及 `ErrorCode`。写操作通过 `System.Diagnostics.Trace` 记录调用意图，可由应用配置监听器。
- `WaitMotionEndAsync` 在后台轮询电机和轴的运动位，返回 `AcsAxisStatus`；已经停止时也可直接返回。调用方检查 `HasError`、`IsInPosition` 及位置容差，决定业务是否成功。它不标识某一条运动指令，调用方负责同轴动作顺序。
- 等待轮询之间释放连接锁；取消或超时只结束等待，不停轴、不停止 Buffer。正在进行的 SDK 调用不能被取消，等待超时和取消的响应可能延后至当前同步调用返回；通信超时与运动等待超时分别设置。
- `Halt` 和 `Kill` 保留 ACS 的不同减速语义；`Kill` 不等同于硬件急停。`StopBuffer` 也不隐含调用停轴指令。
- 状态数据是顺序查询结果，不是同步采集快照。反馈/参考位置和参数值均沿用控制器单位。
- 变量 `buffer=-1` 表示全局作用域；指定 Buffer 号读取局部变量。标量可用 `index`、`column` 访问数组元素。一维读取使用起始下标和数量，二维使用起始行/列及数量；写入范围由数组形状推导，空数组不发送。
- `Command` 和 `Transaction` 原样传递文本，不补换行或改写语句。特殊 SDK 能力通过 `WithNative` 访问；回调必须同步且短，不保留 `Api`、不改变连接生命周期、不提交异步 SDK 操作、不在其中等待运动结束。多轴同步使用 SDK 多轴接口，不循环模拟同步。

以下示例供流程执行代码组合，未绑定界面或自动执行。`acs` 为调用方持有的已连接实例，数值取自设备配置与步骤参数：

```csharp
using GratingRuler.Devices.Acs;

static async Task<AcsAxisStatus> MoveToStartAsync(AcsController acs, int axis,
    double startPosition, double velocity, TimeSpan timeout, CancellationToken token)
{
    token.ThrowIfCancellationRequested();
    // 调用方按需要提前使能及设置其他运动参数。
    acs.SetVelocity(axis, velocity);
    acs.MoveAbsolute(axis, startPosition);
    AcsAxisStatus status = await acs.WaitMotionEndAsync(axis, timeout, token);
    if (status.HasError || !status.IsInPosition)
        throw new InvalidOperationException($"轴 {axis} 已停止，但未满足到位条件：{status}");
    return status; // 稳定时间、位置容差和采集方式由上层决定。
}
```

控制器程序可以独立组合，变量名称及范围必须与实际 ACSPL+ 程序一致：

```csharp
acs.WriteReal("target", targetPosition, buffer: buffer);
acs.WriteInteger("cycles", cycles, buffer: buffer);
acs.RunBuffer(buffer);
```

`RunBuffer` 返回不代表执行成功。上层查询 `GetBufferState` 和程序自定义完成/错误变量，确认采集成功完成后，再按程序定义的有效数据长度读取：

```csharp
double[] samples = acs.ReadReals("samples", start: 0, count: sampleCount, buffer: buffer);
```

需要多轴或特殊选项时使用 SDK 原有能力，例如：

```csharp
acs.WithNative(api => api.ToPointM(ACS.SPiiPlusNET.MotionFlags.ACSC_NONE,
    axes, positions)); // axes 为 ACS.SPiiPlusNET.Axis[]，positions 为 double[]。
```

这些接口不读取 `TestItem`。测试动作、姿态调整、单位转换及数据分析仍由上层执行代码组合。

## 后续设备接入

1. 在现有执行链路中接入 DUT、基准和采集驱动，替换明确标记的未采集阶段，并补齐分析和数据存储。
2. 当前提供流程运动和停止；若后续增加 JOG，应同时实现按下、释放、丢失捕获、失焦与切页停止路径。
3. 完善轴、通道、触发源、坐标系、同步和质量配置；二维数据、模拟量单位及原始值随真实协议扩展。
4. 接入分析与合格判定前核对计算约定、同步方式和评价阈值；T06 执行与噪声实际供断电切换尚未开放，断电对象仍需确认。
5. 按实际采集吞吐量实现图表和 UI 刷新节流，再接入会话持久化、查询、导出及报警确认。

## 验证记录

2026-11-30：流程执行链路、工作台及维护页接入后，使用 .NET SDK 8.0.302 编译 Debug、Release，输出位于 `GratingRuler/bin/WorkflowExecution/Debug/` 和 `Release/`，均为 0 警告、0 错误。离线检查项目也已编译通过；检查了 XAML 格式和 `Execution` 绑定属性名。按用户要求本次仅完成编译，未执行离线检查、未启动应用、未连接设备。布局交互、实际到位/停止及通信行为仍待运行验证。

2026-11-30：ACS 薄封装使用本机 .NET SDK 8.0.302 的 MSBuild 完成 Debug、Release 编译，均无警告和错误；输出分别位于 `GratingRuler/bin/AcsIntegration/Debug/`、`GratingRuler/bin/AcsIntegration/Release/`。检查了 x64 apphost 与两个 ACS DLL 的输出。仅做源码、程序集元数据及 PE 依赖检查，未运行应用、仿真或设备测试。编译命令（Release 将 Configuration 和 OutputPath 对应替换）：

```powershell
dotnet "C:\Program Files\dotnet\sdk\8.0.302\MSBuild.dll" .\GratingRuler.sln -target:Build -property:Configuration=Debug -property:OutputPath=bin/AcsIntegration/Debug/ -verbosity:minimal -consoleloggerparameters:Summary -nologo
```

2026-11-20：加入顺序流程和通用准备姿态后执行 `dotnet build .\GratingRuler.sln -c Debug --no-restore`，0 警告、0 错误。未启动程序或连接硬件；步骤编辑、保存恢复及界面布局尚待运行验收。

2026-11-10：配置界面调整后执行 `dotnet build .\GratingRuler.sln -c Debug --no-restore`，0 警告、0 错误。未启动程序、未执行交互测试或连接硬件。新增频率、状态、姿态、计算参数的保存恢复及切换交互仍需运行验收。

2026-11-09：使用本机 .NET SDK 8.0.302 编译 Debug。未启动桌面程序，未执行运行时测试，未连接硬件。实际窗口布局、DPI 缩放、键盘导航和保存恢复交互仍需运行验收。

2026-11-20：流程改为圆圈箭头及独立配置弹窗。原 Debug 输出被运行中的程序占用，改用 `dotnet build .\GratingRuler.sln -c Debug --no-restore -p:OutputPath=bin/WorkflowPreview/` 编译通过，0 警告、0 错误。未启动新程序或执行交互测试。

## 2026-12-08 状态机实现验证

实现 V1.0 整机/测试项状态机及独立安全监控，主程序和离线检查项目以现有 .NET 10 SDK、net8.0-windows、x64、现有 ACS SDK 编译。仅编译，未启动应用、未运行离线检查、未连接设备。实际界面、并发时序、设备监控和停止响应仍需运行验证。
