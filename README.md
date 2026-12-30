# K9 战宠 Sam：德国黑背（7 Days to Die MOD）

核爆之后，朋友没了，亲人没了。没死的人，也成了僵尸，见面就要你的命。
这世上还认你的，只剩一条狗。它叫 Sam。

《七日杀》V3.5.0 战斗伙伴 MOD：德国黑背 Sam 认主跟随、攻击僵尸、三级吠叫预警、热键指挥（Home 过来 / PgUp 跟随 / PgDn 待命 / H 口哨 / End 让路 / G 攻击准星僵尸），炮台陷阱伤不到它和主人。生命 1000，咬击约 50。需关 EAC。

安装：解压 `K9GermanShepherd_MOD_v1.7.0.zip`，双击「安装.bat」自动编译安装；关 EAC 启动；控制台 `giveself k9Puppy 1`，按住左键约 1 秒召唤。或商人购买「战宠Sam」。

## 征求优化（欢迎 PR / Issue）

作者实测反馈三点，想请社区帮忙优化：
1. **动作连贯性**还不理想（走停顿挫、步态与速度匹配）。已知 Animator 参数：Forward/MovementState/WalkType/IsMoving 等（见日志）。
2. **跟随亲近度**：希望更贴近玩家（现 1-4.5 米活动、走动贴身跟随）。
3. **寻路**：进房间后找不出出来的路（现卡住 3.5 秒传送兜底），希望有更好的室内寻路/开门方案。

## 源码与编译

- `Source/`：C# 源码（C# 5 语法）；`Config/`：XML 配置；`ModInfo.xml` 在根目录，版本 1.7.0
- 编译：克隆后在根目录双击 `BUILD.bat`（调用 `build.ps1`，自动找 Steam 游戏目录、引用 Managed 程序集，排除框架重复项），生成的 `K9GermanShepherd.dll` 在根目录；把整个文件夹放进游戏 `Mods/` 即可（关 EAC）
- `K9GermanShepherd_MOD_v1.7.0.zip` 是给玩家的一键安装包（内含安装脚本），与根目录源码同版

借鉴思路请注明出处，勿直接复制他人代码/素材。

作者：Maeda / HuangBuLaJi
