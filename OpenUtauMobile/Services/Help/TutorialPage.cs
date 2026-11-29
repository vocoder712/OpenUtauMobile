// 帮助页正文：单文件 HTML，无外部资源，样式跟随深色界面。

namespace OpenUtauMobile.Services.Help;

/// <summary>内置教程页面内容。</summary>
internal static class TutorialPage
{
    /// <summary>完整 HTML。</summary>
    internal const string Html = """
<!doctype html>
<html lang="zh-CN"><head><meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<title>帮助与教程</title>
<style>
:root { color-scheme: dark; }
* { box-sizing: border-box; }
body { margin: 0; padding: 16px 16px 48px; background: #14161a; color: #e8eaee;
       font-family: system-ui, -apple-system, "Noto Sans SC", sans-serif; line-height: 1.7; }
h1 { font-size: 20px; margin: 8px 0 4px; }
h2 { font-size: 16px; margin: 28px 0 8px; color: #f0c040; }
h3 { font-size: 14px; margin: 16px 0 6px; color: #c7ccd6; }
p, li { font-size: 14px; color: #d6dae2; }
.nav { display: flex; flex-wrap: wrap; gap: 8px; margin: 12px 0 4px; }
.nav a { font-size: 12px; padding: 6px 10px; border-radius: 999px; background: #1d2026;
         border: 1px solid #2a2e36; color: #8ab4ff; text-decoration: none; }
.card { background: #1a1d22; border: 1px solid #262a31; border-radius: 12px; padding: 12px 14px; margin: 10px 0; }
.code { font-family: ui-monospace, monospace; font-size: 13px; background: #22262d;
        border-radius: 6px; padding: 1px 5px; color: #ffd75e; }
.tip { color: #9aa3b2; font-size: 13px; }
.warn { color: #ff9a7a; font-size: 13px; }
ol, ul { padding-left: 20px; }
kbd { background: #22262d; border: 1px solid #2f343d; border-radius: 4px; padding: 0 4px; font-size: 12px; }
</style></head><body>

<h1>帮助与教程</h1>
<p class="tip">本页是随 App 内置的离线说明，不会联网。</p>

<div class="nav">
  <a href="#start">快速开始</a>
  <a href="#singer">歌手与声库</a>
  <a href="#rvc">RVC</a>
  <a href="#render">渲染与性能</a>
  <a href="#export">导出</a>
  <a href="#faq">常见问题</a>
</div>

<h2 id="start">快速开始</h2>
<ol>
  <li>首页新建或打开工程（<span class="code">.ustx</span>）。</li>
  <li>在「歌手管理 → +」里装一个声库，装完它会出现在歌手列表。</li>
  <li>新建轨道并在轨道头选择歌手，然后创建分片（双击轨道处的空白）写音符和歌词。</li>
  <li>点播放试听；调音曲线在钢琴卷帘里直接拖。</li>
</ol>
<p class="tip">点按轨道可以进更多轨道设置；顶栏的图层图标能切换显示内容。</p>

<h2 id="singer">歌手与声库</h2>
<div class="card">
  <h3>UTAU 声库</h3>
  <p>「+ → UTAU」选 <span class="code">.zip</span>，支持带 <span class="code">character.txt</span> 与 <span class="code">oto.ini</span> 的标准声库。</p>
  <h3>DiffSinger / ENUNU</h3>
  <p>「+ → DiffSinger」选模型包；这类声库必须用 ONNX 模型，不支持原始训练权重。</p>
  <h3>音素器</h3>
  <p>决定「歌词怎么变成音素」。选和声库录音方式一致的那个：日文 CVVC 声库建议用 <b>“JA VCV&CVVC”</b>，
     中文声库建议用 <b>ZH CVVC</b>
     选错的典型表现是音符变红、显示 <span class="code">error</span> 或没有声音。</p>
</div>

<h2 id="rvc">RVC</h2>
<div class="card">
  <h3>两种安装方式</h3>
  <ol>
    <li><b>直接装 .pth</b>：「+ → RVC（.pth文件）」选模型，手机会自己转成 ONNX，不需要电脑。
        分三页：确认模型 → 选检索索引 → 填歌手信息。</li>
    <li><b>装 .rvc.zip</b>：用 PC 上的转换工具打好的包，适合批量分发。</li>
  </ol>
  <h3>引导声库</h3>
  <p>RVC 只换音色，<b>歌词是引导声库唱出来的</b>。引导声库决定咬字与语言：</p>
  <p>设置 → <b>RVC相关</b> → 引导声库设置及其语言，分别指定中文 / 日文 / 英文的引导声库，
     对所有 RVC 歌手生效。查表时会按「清单同语言 → 中/日/英设置 → 包内自带」的顺序依次尝试。</p>
  <p class="warn">没有引导声库时只能发元音；跨语言音素器（AA to BB）暂不支持。</p>
  <h3>检索索引</h3>
  <p>训练时配布的 <span class="code">.index</span>（FAISS IVF-Flat）或现成 <span class="code">.npy</span> 都能装，
     手机上会转成 float16 存进声库，检索后音色更贴近。</p>
</div>

<h2 id="render">渲染与性能</h2>
<ul>
  <li>默认渲染器 <b>WORLDline-R2</b> 这个需要声码器依赖包，可在「依赖管理」里安装。可以去GitHub上找openvpi下载（oudep格式）；HifiSampler 也依赖它。</li>
  <li>RVC 歌手每句要渲染两次（引导声库 + 转换），1 秒音频大约 2～3 秒计算，长句会明显变慢。</li>
  <li>结果按乐句缓存，只有改动过的乐句会重算；换模型或换引导声库后需要重新渲染。</li>
  <li>设置里可调 ONNX 运行后端与渲染线程数；发热或卡顿时优先减少线程。</li>
</ul>

<h2 id="export">导出</h2>
<p>顶栏菜单 → 导出，可选混音 WAV 或分轨。导出复用当前工程的渲染结果，长度与轨道对齐。</p>

<h2 id="faq">常见问题</h2>
<div class="card">
  <h3>音符显示 error / 变红</h3>
  <p>音素器找不到别名。确认：音素器语言与声库一致；声库的 <span class="code">oto.ini</span> 里有对应别名；
     装了 RVC 声库时，引导声库设置里选过同语言的声库。</p>
  <h3>RVC 装好了，但还是引导声库的声音</h3>
  <p>说明转换没跑起来、退回了原音。打开「歌手详情」看错误提示；常见原因是缺内容编码器（旧声库），
     新版会在缺失时自动用 App 内置的那份。</p>
  <h3>RVC 出来的音色发毛 / 气息很重</h3>
  <p>多数是引导声库本身气息重。换一个录音干净的 CV / CVVC 声库当引导，比调参数有效。</p>
  <h3>多说话人模型</h3>
  <p>当前固定使用 0 号说话人。若 0 号不是想要的那个音色，声音会像另一个人。</p>
  <h3>装新 APK 提示签名冲突</h3>
  <p>签名换过之后不能覆盖安装，先卸载旧版再装；之后同签名的版本可以正常升级。</p>
</div>

<p class="tip">更多介绍见仓库里的 <span class="code">UIIntroductions.md</span>。</p>
</body></html>
""";
}
