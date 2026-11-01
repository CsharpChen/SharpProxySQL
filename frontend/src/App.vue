<!--
  根组件：只承载 <router-view />，登录页与 AdminLayout 由路由决定，自身不处理布局与鉴权。
  无 props/emits；由 main.js 挂载。
-->
<template>
  <router-view />
</template>

<script setup>
// 无本地状态：Pinia、Router 与主题均在 main.js 中初始化
</script>
