# 云同步研究：两端都离线改过，怎样合并

范围：[Windows d5ae2aa](https://github.com/IxinorTyan/SuzuEmojy/commit/d5ae2aad0f6fcc7ed23adb27cabd31891a727b6f) 与 [Android 26ddc0f](https://github.com/IxinorTyan/SuzuEmojy_Android/commit/26ddc0faa712e586122074875a15014214cde37c)。以下是实验和候选规则；当前已发布行为见 [使用说明](cloud-sync.md)。

建议保留现有按图片合并的方式。GitHub 和 S3 负责存图片、校验发布版本，应用负责判断删除、编辑和分组。图片的关键词、分组与排序都在同一份清单里，直接用 Git 做文本合并不能表达这些操作。也不需要让用户另装同步服务或在设备上保存 Git 历史。

## 本次复现

用 Windows .NET 8 客户端程序集、独立临时图库和本机 Git 裸仓跑正式同步入口；另在 Lab 里用本地 Git 和 Moto 模拟 S3 跑原型。均用合成图片，未访问真实云图库。Lab 调用的是实验环境的 Windows / JVM 合并器，不代表正式 Android APK 或线上服务已经实现了重试。

| 场景 | 实验结果 |
| --- | --- |
| 两台设备都已有一张 PNG，分别新增不同 GIF。A 读完清单后、发布前让 B 完整同步 | Windows 正式逻辑拒绝 A 的旧写入；手动重跑 A，上传 1、下载 1。B 再同步，两边都是相同的 3 张 |
| A 删 PNG，B 同时改这张 PNG 和另一张 GIF 的关键词 | Windows 保住 B 的编辑，但整轮暂停，另一张 GIF 的关键词也没传到云端 |
| 在内存里用现有合并器排除这张冲突图，分别保留云端当前记录和本机上次共同记录 | 另一张 GIF 的关键词进入候选清单；云端没有把 PNG 复活，本机仍有判断冲突的依据。只验证了合并计算，没有落盘或重启验证 |
| A 从本机删掉剩下 2 张，再普通同步 | 云端移除 2/2，未要求额外确认。离线的第三台仍有原来的 3 张，未让它继续应用删除 |
| Lab：A 新增 GIF，B 修改另一张图，第一次发布前插入 B 的同步 | Git 和模拟 S3 均观察到 A 两次发布使用不同的起始版本，自动重算后双方变动都保留 |
| Lab：A 改关键词，B 抢先删掉同一张图 | 两种存储都在重算后发现内容冲突，没有第二次发布。实验回调明确选择保留后，双方拿到带新关键词的图片 |

## 开源项目里可以借鉴的部分

| 证据 | 借鉴方式 |
| --- | --- |
| [Joplin 删除与编辑的测试](https://github.com/laurent22/joplin/blob/b51a8eee74a52b4030e80da478fca4000f94955c/packages/lib/services/synchronizer/Synchronizer.conflicts.test.ts#L272-L302) · [空同步目标测试](https://github.com/laurent22/joplin/blob/b51a8eee74a52b4030e80da478fca4000f94955c/packages/lib/services/synchronizer/Synchronizer.basics.test.ts#L524-L539) | 远端已删、本地又改的笔记进入冲突列表，编辑内容仍在；部分存储还会拦截空目标造成的误删。图库需要保留冲突图的可恢复版本，不必重复存一份所有图片 |
| [Syncthing 删除获胜时的处理](https://github.com/syncthing/syncthing/blob/e6c1681123962c91fd60579bfd3df1db6457a65a/lib/model/folder_sendrecv.go#L954-L958) | 文件冲突时能把本地内容移作冲突副本。我们的图片按内容识别，单纯改文件名可能被去重；用原图加待处理标记更合适 |
| [rclone bisync 双向删除检查](https://github.com/rclone/rclone/blob/babfeb4683551bd1ff7bad22fa74ca8895a422bb/cmd/bisync/operations.go#L351-L381) · [计算方式](https://github.com/rclone/rclone/blob/babfeb4683551bd1ff7bad22fa74ca8895a422bb/cmd/bisync/deltas.go#L547-L555) · [默认值](https://github.com/rclone/rclone/blob/babfeb4683551bd1ff7bad22fa74ca8895a422bb/cmd/bisync/cmd.go#L70) | 写入前分别检查两侧相对旧清单的删除比例，默认超过 50% 触发。可另做可访问性检查。图库应按真实移除的图片算，新增不能抵消删除 |
| [Git 旧版本拒写测试](https://github.com/git/git/blob/b8df996a24bc06948c56486b388fbc1434fcb18b/t/t5533-push-cas.sh#L75-L81) · [client-go 的冲突重试](https://github.com/kubernetes/client-go/blob/1bb406b789ffb5f131e72ac1f1678f03f1031f1f/util/retry/util.go#L68-L95) | 校验旧版本。明确是版本过期时，每次重取最新数据、重新计算，并限制次数。后者是通用并发写入模式，不是图库依赖 |
| [GitJournal 同步按钮](https://github.com/GitJournal/GitJournal/blob/c8a67e098db06335762f822d7733c330f4bd0d6b/lib/widgets/sync_button.dart#L49-L119) · [待处理数量](https://github.com/GitJournal/GitJournal/blob/c8a67e098db06335762f822d7733c330f4bd0d6b/lib/widgets/sync_button.dart#L170-L191) · [Obsidian Git](https://github.com/Vinzent03/obsidian-git/blob/71599f0064a66865c00a08bb0e0e46e6bb28e7c1/src/gitActions.ts#L693-L741) | 用户只需看到进度、哪些变动完成了、还有几项待处理。Obsidian Git 有未解冲突时会挡住推送，不适合照搬到整座图库 |
| [Remotely Save 的阈值设置](https://github.com/remotely-save/remotely-save/blob/c554d5828eb9c84597d0b09c14fb83a60b0ddd29/src/main.ts#L160) · [授权范围](https://github.com/remotely-save/remotely-save/blob/c554d5828eb9c84597d0b09c14fb83a60b0ddd29/LICENSE) | 可参考异常变动阈值的交互。其同步入口引用 pro 目录，授权与普通 src 不同，不直接移植实现 |

## 建议按这个顺序改

### 1. 普通同步也要识别批量删除

手动与静默共用检查，在写云端、应用本机变更之前分别计算。对云端，比对云端当前图片和准备发布的图片；对本机，比对本机实际图片和应用后会保留的图片。排除跳过、待处理、重复文件名、分组图标。只数移除，不看总数净变化。若一个图片键对应多份本地文件，确认界面应额外告知受影响的文件数。

候选阈值（产品建议，尚未定稿）：任一方向将原有图片全部移除，或移除至少 10 张且达到该侧原有图片的 30%，或一次移除至少 100 张。例：删 1/20 正常；删 2/2、30/100、100/1800 暂停。一次删掉全部旧图再加同样多的新图也要拦截。新机空库没有共同记录，应先合并；已有历史却读不到云清单、扫描不完整或图库位置异常时，先排查读取问题，不提供强行删除的快捷确认。

静默任务不弹窗，不推进本轮基线。点云朵先看「将从云端移除 30 张，本机移除 2 张」，可取消或仅确认本次。确认绑定图库标识、云版本、本机快照和两份具体移除集合；中途变了就重算，不能沿用原确认。专门的「清空云端」继续走独立重置流程，不能把它当成普通删光。

### 2. 只有发布版本过期才自动重算

- Windows 的 [GitHubStore](../win_frontend/Runtime/GitHubStore.cs) 把旧写入报为普通 IOException。Android 的 [CloudGit](https://github.com/IxinorTyan/SuzuEmojy_Android/blob/26ddc0faa712e586122074875a15014214cde37c/app/src/main/java/com/suzu/test/resource/sync/CloudGit.kt#L175-L183) 有 Stale 类型，但 [会话层](https://github.com/IxinorTyan/SuzuEmojy_Android/blob/26ddc0faa712e586122074875a15014214cde37c/app/src/main/java/com/suzu/test/ui/cloud/CloudSyncViewModel.kt#L136-L175) 会把这种错误当作非临时错误，启用的定时任务可能被关闭。应统一为单独的版本过期结果。
- 只针对普通同步的 Git 旧版本拒写、S3 **清单**条件写失败。图片 PUT 返回 412 可能只是相同内容已存在，沿用校验流程；不能把任意 HTTP 409、超时、权限错误都当作抢写。返回不明时先查已发布回执，避免重复提交。
- 第一次被拒，短暂随机等待后重建存储会话，重新读云端和本机、检查回执、重算合并与删除量，最多自动再试一次。仍有竞争就留到下一轮，保留原同步频率；不重放旧清单、不重试清空或跨图库重置的确认。只记录最终成功的变动。

### 3. 同图删改才需要人选，其他图继续

按上次共同清单、本机、云端三方比较。若一边删除、另一边改了同一张的关键词或所属分组，把这张标为待处理；无争议图片照常同步。不是按整库修改时间覆盖，也不是把所有变动都改成手动审批。

| 方向 | 待定期间 | 选择保留 | 选择删除 |
| --- | --- | --- | --- |
| 云端删，本机改 | 本机留原图和编辑，云端不复活 | 将本机这张和编辑发回云端 | 从本机移除 |
| 本机删，云端改 | 本机不自动恢复，云端留编辑版本 | 从云端取回并恢复 | 从云端移除 |

优先复用 [SyncMerge](../win_frontend/Runtime/SyncMerge.cs) 的暂缓集合和 [SyncHistory](../win_frontend/Runtime/SyncHistory.cs) 保留上次共同记录的能力。暂缓原因要区分损坏与冲突。云端待定项维持云端版本，本机保留现状，共同记录保留冲突前的依据。确认时重新检查该图状态。若分组本身也被删除或重命名，不能丢失原有分组关系再提示用户解决，应连同相关分组一起暂缓。

不能只去掉抛异常的代码。当前 [Windows](../win_frontend/Runtime/CloudSync.cs) 和 [Android](https://github.com/IxinorTyan/SuzuEmojy_Android/blob/26ddc0faa712e586122074875a15014214cde37c/app/src/main/java/com/suzu/test/resource/sync/CloudSync.kt) 的最近变动统计假定被排除的图片不在有效本机清单里。若暂缓的是可读的编辑图，直接套用会把它误报成「本机移除」。回收、历史、计数和预览都要按实际落地结果计算。

云朵显示待处理数量，点击先进入有争议的图片，提供「保留」「删除」。本机有图就读本机；只有云端有图时，用户点开再按需取单张，离线时保留待定。正常同步不增加操作步骤。没有待处理项时，维持现在的一键同步。

## 实现后必须补的验证

- 两端分别先写，双方各增删不同图；抢写重算后遇到同图删改；连续两次抢写；收到云端成功回执前断线；清空期间旧设备重试。
- 同图删改两个方向各测保留、删除、暂不处理；在另有新图和分组修改时重启两次，确认未选的图不丢、不复活、不重复计数，也不阻塞其他图。
- 批量删除门槛上下各一例、旧图全部替换、坏图和目录不可读、未同步新机、用户确认后云版本变化、两端都删除同一张。拒绝时不发布、不回收、不推进共同记录。
- Windows 与 Android 真实客户端跨端跑 Git 和 S3，核对两端图片键、关键词、所属分组、排序和回收结果。独立验证真实账号的连续后台周期，不用原型或本机实验替代。
