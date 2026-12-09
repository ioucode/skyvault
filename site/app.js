(() => {
  const root = document.documentElement;
  const saved = localStorage.getItem('skyvault-theme');
  if (saved === 'light' || saved === 'dark') {
    root.dataset.theme = saved;
  }

  const themeBtn = document.getElementById('theme-toggle');
  const updateLabel = () => {
    const isDark = root.dataset.theme === 'dark' ||
      (!root.dataset.theme && window.matchMedia('(prefers-color-scheme: dark)').matches);
    themeBtn.textContent = isDark ? '☀ 浅色' : '🌙 深色';
  };
  if (themeBtn) {
    updateLabel();
    themeBtn.addEventListener('click', () => {
      const isDark = root.dataset.theme === 'dark' ||
        (!root.dataset.theme && window.matchMedia('(prefers-color-scheme: dark)').matches);
      const next = isDark ? 'light' : 'dark';
      root.dataset.theme = next;
      localStorage.setItem('skyvault-theme', next);
      updateLabel();
    });
  }

  // 代码块一键复制
  document.querySelectorAll('.code-block').forEach((block) => {
    const pre = block.querySelector('pre');
    if (!pre) return;
    const btn = document.createElement('button');
    btn.className = 'copy-btn';
    btn.type = 'button';
    btn.textContent = '复制';
    btn.addEventListener('click', async () => {
      try {
        await navigator.clipboard.writeText(pre.innerText);
        btn.textContent = '已复制';
        setTimeout(() => { btn.textContent = '复制'; }, 1500);
      } catch {
        btn.textContent = '复制失败';
      }
    });
    block.appendChild(btn);
  });

  // 截图灯箱预览
  const lb = document.getElementById('lightbox');
  const lbImg = document.getElementById('lightbox-img');
  const lbCap = document.getElementById('lightbox-caption');
  const lbClose = document.getElementById('lightbox-close');
  if (lb && lbImg && lbCap) {
    const closeLb = () => { lb.hidden = true; lbImg.src = ''; };
    document.querySelectorAll('.shot').forEach((fig) => {
      fig.addEventListener('click', () => {
        lbImg.src = fig.dataset.full || '';
        lbImg.alt = fig.dataset.caption || '';
        lbCap.textContent = fig.dataset.caption || '';
        lb.hidden = false;
      });
    });
    lb.addEventListener('click', (e) => { if (e.target === lb) closeLb(); });
    if (lbClose) lbClose.addEventListener('click', closeLb);
    document.addEventListener('keydown', (e) => { if (e.key === 'Escape' && !lb.hidden) closeLb(); });
  }

  // 左侧目录滚动高亮
  const tocLinks = Array.from(document.querySelectorAll('.toc a'));
  const sections = tocLinks
    .map((a) => document.querySelector(a.getAttribute('href')))
    .filter(Boolean);

  if (sections.length && 'IntersectionObserver' in window) {
    const observer = new IntersectionObserver((entries) => {
      entries.forEach((entry) => {
        if (entry.isIntersecting) {
          tocLinks.forEach((a) => a.classList.toggle('active', a.getAttribute('href') === '#' + entry.target.id));
        }
      });
    }, { rootMargin: '-15% 0px -70% 0px' });
    sections.forEach((sec) => observer.observe(sec));
  }
})();
