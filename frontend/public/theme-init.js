/*
 * 首屏主题初始化：在样式表与 Vue 应用加载前决定 html.dark。
 * 通过独立静态脚本加载，满足 CSP script-src 'self'，同时避免亮色用户看到暗色闪屏。
 */
(function () {
  try {
    var key = 'ah.theme';
    var stored = localStorage.getItem(key);
    var mode = stored === 'light' || stored === 'dark' || stored === 'system' ? stored : 'dark';
    var systemDark = !!(window.matchMedia && window.matchMedia('(prefers-color-scheme: dark)').matches);
    var dark = mode === 'dark' || (mode === 'system' && systemDark);
    var root = document.documentElement;
    root.classList.toggle('dark', dark);
    root.setAttribute('data-theme', mode);
    root.style.colorScheme = dark ? 'dark' : 'light';
  } catch (error) {
    document.documentElement.classList.add('dark');
  }
})();
