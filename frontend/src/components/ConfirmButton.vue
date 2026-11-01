<!--
  危险操作确认按钮：el-popconfirm 包裹普通按钮，确认后只 emit('confirm')，请求与错误处理由父组件负责。
  props 覆盖确认文案与按钮形态；emits: confirm。
-->
<template>
  <el-popconfirm
    :title="title"
    :confirm-button-text="confirmButtonText"
    :cancel-button-text="cancelButtonText"
    :confirm-button-type="type"
    width="300"
    @confirm="$emit('confirm')"
  >
    <template #reference>
      <el-button
        :type="buttonType"
        :size="size"
        :disabled="disabled"
        :plain="plain"
        :link="link"
      >
        <slot />
      </el-button>
    </template>
  </el-popconfirm>
</template>

<script setup>
// 只做二次确认与事件转发，不内置请求/loading，便于在不同危险操作中复用
defineProps({
  title: { type: String, default: '确定执行此操作吗？' },
  confirmButtonText: { type: String, default: '确定' },
  cancelButtonText: { type: String, default: '取消' },
  type: { type: String, default: 'primary' },
  buttonType: { type: String, default: 'primary' },
  size: { type: String, default: 'default' },
  disabled: { type: Boolean, default: false },
  plain: { type: Boolean, default: false },
  link: { type: Boolean, default: false }
})
defineEmits(['confirm'])
</script>
